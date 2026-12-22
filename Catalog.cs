using Microsoft.Data.SqlClient;

namespace DbSync;

public sealed record ModuleInfo(
    string Schema, string Name, string Type, string? Definition, bool AnsiNulls, bool QuotedIdentifier,
    string? ParentSchema, string? ParentName, bool IsDisabled, bool IsDatabaseTrigger);

public sealed record ColumnInfo(
    int ObjectId, int ColumnId, string Name, string TypeSchema, string TypeName, bool IsUserType,
    short MaxLength, byte Precision, byte Scale, bool IsNullable, bool IsIdentity, bool IsComputed,
    bool IsRowGuidCol, bool IsSparse, string? Collation, string? Seed, string? Increment,
    string? ComputedDefinition, bool IsPersisted, string? DefaultName, string? DefaultDefinition,
    bool DefaultSystemNamed, int GeneratedAlwaysType);

public sealed record TableInfo(int ObjectId, string Schema, string Name, int TemporalType, bool IsMemoryOptimized)
{
    public List<ColumnInfo> Columns { get; } = [];
}

public sealed record IndexColumn(string Name, int KeyOrdinal, bool Descending, bool Included);

public sealed record IndexInfo(
    int ObjectId, int IndexId, string Name, string TypeDesc, bool IsPrimaryKey, bool IsUniqueConstraint,
    bool IsUnique, string? Filter, byte FillFactor, bool IsPadded, bool IgnoreDupKey, bool IsSystemNamed,
    string? Compression, string Signature, string ParentType)
{
    public List<IndexColumn> Columns { get; } = [];
}

public sealed record ForeignKeyInfo(
    int ObjectId, int ParentObjectId, string Name, bool IsSystemNamed, bool IsDisabled, bool IsNotTrusted,
    string DeleteAction, string UpdateAction, bool NotForReplication, string RefSchema, string RefTable, string Signature)
{
    public List<(string Parent, string Referenced)> Columns { get; } = [];
}

public sealed record CheckInfo(int ParentObjectId, string Name, string Definition, bool IsSystemNamed, bool IsDisabled, bool IsNotTrusted);

public sealed record TableTypeInfo(int TypeTableObjectId, string Schema, string Name, string Signature)
{
    public List<ColumnInfo> Columns { get; } = [];
}

public sealed record AliasTypeInfo(string Schema, string Name, string BaseType, short MaxLength, byte Precision, byte Scale, bool IsNullable);

public sealed record SequenceInfo(string Schema, string Name, string TypeName, string Start, string Increment, string Min, string Max, bool Cycle, bool Cached, int? CacheSize);

public sealed record SynonymInfo(string Schema, string Name, string BaseObject);

public sealed record UnsupportedObject(string Schema, string Name, string TypeDesc);

/// <summary>Everything dbsync knows about a database, read with a handful of catalog queries.</summary>
public sealed class Catalog
{
    public string DatabaseName = "";
    public string DefaultCollation = "";
    public List<string> Schemas = [];
    public List<ModuleInfo> Modules = [];
    public Dictionary<int, TableInfo> Tables = [];
    public List<IndexInfo> Indexes = [];
    public List<ForeignKeyInfo> ForeignKeys = [];
    public List<CheckInfo> Checks = [];
    public Dictionary<int, TableTypeInfo> TableTypes = [];
    public List<AliasTypeInfo> AliasTypes = [];
    public List<SequenceInfo> Sequences = [];
    public List<SynonymInfo> Synonyms = [];
    public List<UnsupportedObject> Unsupported = [];
    /// <summary>object_id â†’ (schema, name) for tables, views and table-type tables.</summary>
    public Dictionary<int, (string Schema, string Name, string Type)> Objects = [];

    // ---------------------------------------------------------------- shared SQL fragments
    // The same expressions run at extract time (to embed the expected value in the script) and
    // at deploy time (to compare against the target), so both sides always agree.

    // Signatures are lower-case and built only from what a CREATE statement says, so dbsync can also
    // compute them from a (hand-edited) script at deploy time - see Signatures.cs, which must stay in step.

    public static string IndexSignatureSql(string i) => $"""
        LOWER(CONCAT(CASE WHEN {i}.is_unique = 1 THEN 'u' ELSE 'n' END, '|', {i}.type_desc COLLATE DATABASE_DEFAULT, '|k:',
            ISNULL(STUFF((SELECT ',' + c.name COLLATE DATABASE_DEFAULT + CASE WHEN ic.is_descending_key = 1 THEN ' d' ELSE ' a' END
                FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE ic.object_id = {i}.object_id AND ic.index_id = {i}.index_id AND ic.key_ordinal > 0
                ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, ''), ''),
            '|i:', ISNULL(STUFF((SELECT ',' + c.name COLLATE DATABASE_DEFAULT
                FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE ic.object_id = {i}.object_id AND ic.index_id = {i}.index_id AND ic.key_ordinal = 0
                ORDER BY LOWER(c.name) COLLATE Latin1_General_BIN2 FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, ''), ''),
            '|f:', REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                ISNULL({i}.filter_definition COLLATE DATABASE_DEFAULT, ''), '[', ''), ']', ''), '(', ''), ')', ''), ' ', ''), CHAR(9), ''), CHAR(13), ''), CHAR(10), '')))
        """;

    public static string ForeignKeySignatureSql(string fk) => $"""
        CONCAT(OBJECT_SCHEMA_NAME({fk}.referenced_object_id) COLLATE DATABASE_DEFAULT, '.', OBJECT_NAME({fk}.referenced_object_id) COLLATE DATABASE_DEFAULT, '|',
            STUFF((SELECT ',' + pc.name COLLATE DATABASE_DEFAULT + '>' + rc.name COLLATE DATABASE_DEFAULT
                FROM sys.foreign_key_columns fkc
                JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
                JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
                WHERE fkc.constraint_object_id = {fk}.object_id
                ORDER BY fkc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, ''))
        """;

    /// <param name="tableObjectId">SQL expression yielding the type_table_object_id.</param>
    public static string TableTypeSignatureSql(string tableObjectId) => $"""
        LOWER(STUFF((SELECT ',' + c.name COLLATE DATABASE_DEFAULT + ':' + CASE
                    WHEN ty.is_user_defined = 1 THEN ty.name COLLATE DATABASE_DEFAULT
                    WHEN ty.name IN ('nvarchar', 'nchar') THEN ty.name COLLATE DATABASE_DEFAULT + '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(c.max_length / 2 AS varchar(10)) END + ')'
                    WHEN ty.name IN ('varchar', 'char', 'varbinary', 'binary') THEN ty.name COLLATE DATABASE_DEFAULT + '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(c.max_length AS varchar(10)) END + ')'
                    WHEN ty.name IN ('decimal', 'numeric') THEN ty.name COLLATE DATABASE_DEFAULT + '(' + CAST(c.precision AS varchar(10)) + ',' + CAST(c.scale AS varchar(10)) + ')'
                    WHEN ty.name IN ('datetime2', 'time', 'datetimeoffset') THEN ty.name COLLATE DATABASE_DEFAULT + '(' + CAST(c.scale AS varchar(10)) + ')'
                    ELSE ty.name COLLATE DATABASE_DEFAULT END
                + ':' + CAST(c.is_nullable AS varchar(1))
            FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE c.object_id = {tableObjectId}
            ORDER BY c.column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, ''))
        """;

    // ---------------------------------------------------------------- reader

    public static Catalog Read(string connectionString, int timeoutSeconds)
    {
        var cat = new Catalog();
        using var cn = new SqlConnection(connectionString);
        cn.Open();

        Query(cn, timeoutSeconds, "SELECT DB_NAME(), CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))", r =>
        {
            cat.DatabaseName = r.GetString(0);
            cat.DefaultCollation = r.IsDBNull(1) ? "" : r.GetString(1);
        });

        Query(cn, timeoutSeconds, "SELECT name FROM sys.schemas WHERE schema_id >= 5 AND schema_id < 16384 ORDER BY name",
            r => cat.Schemas.Add(r.GetString(0)));

        Query(cn, timeoutSeconds, """
            SELECT o.object_id, s.name, o.name, RTRIM(o.type)
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type IN ('U', 'V', 'TT')
            """, r => cat.Objects[r.GetInt32(0)] = (r.GetString(1), r.GetString(2), r.GetString(3)));

        Query(cn, timeoutSeconds, """
            SELECT s.name, o.name, RTRIM(o.type), m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier,
                   ps.name, p.name, ISNULL(t.is_disabled, 0)
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.sql_modules m ON m.object_id = o.object_id
            LEFT JOIN sys.triggers t ON t.object_id = o.object_id
            LEFT JOIN sys.objects p ON p.object_id = o.parent_object_id AND o.type = 'TR'
            LEFT JOIN sys.schemas ps ON ps.schema_id = p.schema_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('P', 'V', 'FN', 'IF', 'TF', 'TR')
            """, r => cat.Modules.Add(new ModuleInfo(
                r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetBoolean(4), r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7),
                r.GetBoolean(8), false)));

        Query(cn, timeoutSeconds, """
            SELECT t.name, m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier, t.is_disabled
            FROM sys.triggers t JOIN sys.sql_modules m ON m.object_id = t.object_id
            WHERE t.parent_class = 0 AND t.is_ms_shipped = 0
            """, r => cat.Modules.Add(new ModuleInfo(
                "", r.GetString(0), "TR", r.IsDBNull(1) ? null : r.GetString(1), r.GetBoolean(2), r.GetBoolean(3),
                null, null, r.GetBoolean(4), true)));

        Query(cn, timeoutSeconds, """
            SELECT s.name, o.name, o.type_desc
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('PC', 'FS', 'FT', 'AF', 'TA', 'X')
            """, r => cat.Unsupported.Add(new UnsupportedObject(r.GetString(0), r.GetString(1), r.GetString(2))));

        Query(cn, timeoutSeconds, """
            SELECT t.object_id, s.name, t.name, t.temporal_type, t.is_memory_optimized
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
            """, r =>
        {
            var t = new TableInfo(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetByte(3), r.GetBoolean(4));
            cat.Tables[t.ObjectId] = t;
        });

        Query(cn, timeoutSeconds, $"""
            SELECT tt.type_table_object_id, s.name, tt.name, {TableTypeSignatureSql("tt.type_table_object_id")}
            FROM sys.table_types tt JOIN sys.schemas s ON s.schema_id = tt.schema_id
            WHERE tt.is_user_defined = 1
            """, r =>
        {
            var t = new TableTypeInfo(r.GetInt32(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? "" : r.GetString(3));
            cat.TableTypes[t.TypeTableObjectId] = t;
        });

        Query(cn, timeoutSeconds, """
            SELECT c.object_id, c.column_id, c.name, ts.name, ty.name, ty.is_user_defined, c.max_length, c.precision, c.scale,
                   c.is_nullable, c.is_identity, c.is_computed, c.is_rowguidcol, c.is_sparse, c.collation_name,
                   CAST(ic.seed_value AS nvarchar(50)), CAST(ic.increment_value AS nvarchar(50)),
                   cc.definition, ISNULL(cc.is_persisted, 0),
                   dc.name, dc.definition, ISNULL(dc.is_system_named, 0), CAST(c.generated_always_type AS int)
            FROM sys.columns c
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            JOIN sys.schemas ts ON ts.schema_id = ty.schema_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
            WHERE c.object_id IN (SELECT object_id FROM sys.tables WHERE is_ms_shipped = 0
                                  UNION ALL SELECT type_table_object_id FROM sys.table_types WHERE is_user_defined = 1)
            ORDER BY c.object_id, c.column_id
            """, r =>
        {
            var col = new ColumnInfo(
                r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5),
                r.GetInt16(6), r.GetByte(7), r.GetByte(8), r.GetBoolean(9), r.GetBoolean(10), r.GetBoolean(11),
                r.GetBoolean(12), r.GetBoolean(13), r.IsDBNull(14) ? null : r.GetString(14),
                r.IsDBNull(15) ? null : r.GetString(15), r.IsDBNull(16) ? null : r.GetString(16),
                r.IsDBNull(17) ? null : r.GetString(17), r.GetBoolean(18),
                r.IsDBNull(19) ? null : r.GetString(19), r.IsDBNull(20) ? null : r.GetString(20), r.GetBoolean(21),
                r.IsDBNull(22) ? 0 : r.GetInt32(22));
            if (cat.Tables.TryGetValue(col.ObjectId, out var t)) t.Columns.Add(col);
            else if (cat.TableTypes.TryGetValue(col.ObjectId, out var tt)) tt.Columns.Add(col);
        });

        Query(cn, timeoutSeconds, $"""
            SELECT i.object_id, i.index_id, i.name, i.type_desc, i.is_primary_key, i.is_unique_constraint, i.is_unique,
                   i.filter_definition, i.fill_factor, i.is_padded, i.ignore_dup_key, ISNULL(kc.is_system_named, 0),
                   (SELECT TOP 1 p.data_compression_desc FROM sys.partitions p
                     WHERE p.object_id = i.object_id AND p.index_id = i.index_id ORDER BY p.partition_number),
                   {IndexSignatureSql("i")}, RTRIM(o.type)
            FROM sys.indexes i
            JOIN sys.objects o ON o.object_id = i.object_id
            LEFT JOIN sys.key_constraints kc ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
            WHERE i.index_id > 0 AND i.is_hypothetical = 0 AND i.type IN (1, 2, 5, 6)
              AND ((o.type IN ('U', 'V') AND o.is_ms_shipped = 0) OR o.type = 'TT')
            """, r => cat.Indexes.Add(new IndexInfo(
                r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetBoolean(5), r.GetBoolean(6),
                r.IsDBNull(7) ? null : r.GetString(7), r.GetByte(8), r.GetBoolean(9), r.GetBoolean(10), r.GetBoolean(11),
                r.IsDBNull(12) ? null : r.GetString(12), r.GetString(13), r.GetString(14))));

        var indexLookup = cat.Indexes.ToDictionary(i => (i.ObjectId, i.IndexId));
        Query(cn, timeoutSeconds, """
            SELECT ic.object_id, ic.index_id, c.name, ic.key_ordinal, ic.is_descending_key, ic.is_included_column
            FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            ORDER BY ic.object_id, ic.index_id, ic.key_ordinal, ic.index_column_id
            """, r =>
        {
            if (indexLookup.TryGetValue((r.GetInt32(0), r.GetInt32(1)), out var ix))
                ix.Columns.Add(new IndexColumn(r.GetString(2), r.GetByte(3), r.GetBoolean(4), r.GetBoolean(5)));
        });

        Query(cn, timeoutSeconds, $"""
            SELECT fk.object_id, fk.parent_object_id, fk.name, fk.is_system_named, fk.is_disabled, fk.is_not_trusted,
                   fk.delete_referential_action_desc, fk.update_referential_action_desc, fk.is_not_for_replication,
                   rs.name, ro.name, {ForeignKeySignatureSql("fk")}
            FROM sys.foreign_keys fk
            JOIN sys.objects ro ON ro.object_id = fk.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id = ro.schema_id
            WHERE fk.is_ms_shipped = 0
            """, r => cat.ForeignKeys.Add(new ForeignKeyInfo(
                r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4), r.GetBoolean(5),
                r.GetString(6), r.GetString(7), r.GetBoolean(8), r.GetString(9), r.GetString(10), r.GetString(11))));

        var fkLookup = cat.ForeignKeys.ToDictionary(f => f.ObjectId);
        Query(cn, timeoutSeconds, """
            SELECT fkc.constraint_object_id, pc.name, rc.name
            FROM sys.foreign_key_columns fkc
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            ORDER BY fkc.constraint_object_id, fkc.constraint_column_id
            """, r =>
        {
            if (fkLookup.TryGetValue(r.GetInt32(0), out var fk)) fk.Columns.Add((r.GetString(1), r.GetString(2)));
        });

        Query(cn, timeoutSeconds, """
            SELECT cc.parent_object_id, cc.name, cc.definition, cc.is_system_named, cc.is_disabled, cc.is_not_trusted
            FROM sys.check_constraints cc JOIN sys.tables t ON t.object_id = cc.parent_object_id
            WHERE cc.is_ms_shipped = 0
            """, r => cat.Checks.Add(new CheckInfo(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4), r.GetBoolean(5))));

        Query(cn, timeoutSeconds, """
            SELECT s.name, t.name, bt.name, t.max_length, t.precision, t.scale, t.is_nullable
            FROM sys.types t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.types bt ON bt.user_type_id = t.system_type_id
            WHERE t.is_user_defined = 1 AND t.is_table_type = 0 AND t.is_assembly_type = 0
            """, r => cat.AliasTypes.Add(new AliasTypeInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt16(3), r.GetByte(4), r.GetByte(5), r.GetBoolean(6))));

        Query(cn, timeoutSeconds, """
            SELECT s.name, sq.name, TYPE_NAME(sq.user_type_id), CAST(sq.start_value AS nvarchar(100)), CAST(sq.increment AS nvarchar(100)),
                   CAST(sq.minimum_value AS nvarchar(100)), CAST(sq.maximum_value AS nvarchar(100)), sq.is_cycling, sq.is_cached, sq.cache_size
            FROM sys.sequences sq JOIN sys.schemas s ON s.schema_id = sq.schema_id
            """, r => cat.Sequences.Add(new SequenceInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetString(6), r.GetBoolean(7), r.GetBoolean(8), r.IsDBNull(9) ? null : r.GetInt32(9))));

        Query(cn, timeoutSeconds, """
            SELECT s.name, sn.name, sn.base_object_name
            FROM sys.synonyms sn JOIN sys.schemas s ON s.schema_id = sn.schema_id
            """, r => cat.Synonyms.Add(new SynonymInfo(r.GetString(0), r.GetString(1), r.GetString(2))));

        return cat;
    }

    static void Query(SqlConnection cn, int timeout, string sql, Action<SqlDataReader> row)
    {
        using var cmd = new SqlCommand(sql, cn) { CommandTimeout = timeout };
        using var r = cmd.ExecuteReader();
        while (r.Read()) row(r);
    }
}
