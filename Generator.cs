using System.Text;
using static DbSync.SqlText;

namespace DbSync;

/// <summary>One generated file. <see cref="Body"/> is the part dbsync owns: the whole file, or the generated section of a file with a manual section.</summary>
public sealed record GenFile(string RelPath, Area Area, string Label, string Body)
{
    public string BodyHash { get; } = SqlText.Hash(Body);
}

public sealed class GenResult
{
    public Dictionary<string, GenFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Warnings { get; } = [];

    public void Add(GenFile f)
    {
        if (!Files.TryAdd(f.RelPath, f)) Warnings.Add($"two objects map to the same file '{f.RelPath}' - the second one ({f.Label}) was skipped");
    }
}

/// <summary>Turns a <see cref="Catalog"/> into re-runnable scripts, one file per object (per table for keys/indexes/constraints).</summary>
public static class Generator
{
    public static GenResult Generate(Catalog cat, DbSyncConfig cfg, string connectionString)
    {
        var g = new GenResult();
        var functionNames = new HashSet<string>(cat.Modules.Where(m => m.Type is "FN" or "IF" or "TF").Select(m => m.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var u in cat.Unsupported.Where(u => !cfg.IsExcluded(u.Schema, u.Name)))
            g.Warnings.Add($"{Q(u.Schema, u.Name)} is a {u.TypeDesc} - CLR/extended objects are not scripted");

        // ---- schemas
        foreach (var s in cat.Schemas.Where(s => !cfg.IsExcluded(s, "*") && !s.Equals("dbsync", StringComparison.OrdinalIgnoreCase)))
        {
            g.Add(new GenFile($"{Layout.Folder(Area.Schemas).RelPath}/{FileSafe(s)}.sql", Area.Schemas, $"schema {Q(s)}",
                $"IF SCHEMA_ID({N(s)}) IS NULL\n    EXEC({N("CREATE SCHEMA " + Q(s))});\nGO\n"));
        }

        // ---- alias types
        foreach (var t in cat.AliasTypes.Where(t => !cfg.IsExcluded(t.Schema, t.Name)))
        {
            var name = Q(t.Schema, t.Name);
            g.Add(new GenFile(Layout.ObjectFile(Area.Types, t.Schema, t.Name), Area.Types, $"type {name}",
                $"IF TYPE_ID({N(name)}) IS NULL\n    CREATE TYPE {name} FROM {TypeSql("sys", t.BaseType, false, t.MaxLength, t.Precision, t.Scale)}{(t.IsNullable ? " NULL" : " NOT NULL")};\nGO\n"));
        }

        // ---- table types
        foreach (var tt in cat.TableTypes.Values.Where(t => !cfg.IsExcluded(t.Schema, t.Name)))
            g.Add(new GenFile(Layout.ObjectFile(Area.Types, tt.Schema, tt.Name), Area.Types, $"table type {Q(tt.Schema, tt.Name)}", TableTypeBody(cat, tt)));

        // ---- sequences
        foreach (var s in cat.Sequences.Where(s => !cfg.IsExcluded(s.Schema, s.Name)))
        {
            var name = Q(s.Schema, s.Name);
            var cache = s.Cached ? (s.CacheSize is { } n ? $"CACHE {n}" : "CACHE") : "NO CACHE";
            g.Add(new GenFile(Layout.ObjectFile(Area.Sequences, s.Schema, s.Name), Area.Sequences, $"sequence {name}",
                $"IF OBJECT_ID({N(name)}, N'SO') IS NULL\n    CREATE SEQUENCE {name} AS {s.TypeName.ToUpperInvariant()} START WITH {s.Start} INCREMENT BY {s.Increment} " +
                $"MINVALUE {s.Min} MAXVALUE {s.Max} {(s.Cycle ? "CYCLE" : "NO CYCLE")} {cache};\nGO\n"));
        }

        // ---- synonyms
        foreach (var s in cat.Synonyms.Where(s => !cfg.IsExcluded(s.Schema, s.Name)))
        {
            var name = Q(s.Schema, s.Name);
            g.Add(new GenFile(Layout.ObjectFile(Area.Synonyms, s.Schema, s.Name), Area.Synonyms, $"synonym {name}",
                $"IF OBJECT_ID({N(name)}, N'SN') IS NULL\n    CREATE SYNONYM {name} FOR {s.BaseObject};\nGO\n"));
        }

        // ---- tables
        var tables = cat.Tables.Values.Where(t => !cfg.IsExcluded(t.Schema, t.Name)).ToList();
        foreach (var t in tables)
        {
            var name = Q(t.Schema, t.Name);
            if (t.TemporalType != 0) g.Warnings.Add($"{name} is a system-versioned (temporal) table - period columns and SYSTEM_VERSIONING are not scripted");
            if (t.IsMemoryOptimized) g.Warnings.Add($"{name} is memory-optimized - scripted as a disk-based table");
            foreach (var c in t.Columns.Where(c => c.ComputedDefinition is not null))
                if (IdentifierSet(c.ComputedDefinition!).Any(functionNames.Contains))
                    g.Warnings.Add($"{name}.{Q(c.Name)} is computed from a function; functions deploy after tables, so a brand-new database needs the function first");
            g.Add(new GenFile(Layout.ObjectFile(Area.Tables, t.Schema, t.Name), Area.Tables, $"table {name}", TableBody(cat, t)));
        }

        // ---- modules
        foreach (var m in cat.Modules)
        {
            if (m.IsDatabaseTrigger ? cfg.IsExcluded("_database", m.Name) : cfg.IsExcluded(m.Schema, m.Name)) continue;
            if (m.ParentSchema is not null && cfg.IsExcluded(m.ParentSchema, m.ParentName!)) continue;
            var label = m.IsDatabaseTrigger ? $"database trigger {Q(m.Name)}" : $"{TypeLabel(m.Type)} {Q(m.Schema, m.Name)}";
            if (m.Definition is null) { g.Warnings.Add($"{label} is encrypted - not scripted"); continue; }

            var def = ToCreateOrAlter(m.Definition, m.IsDatabaseTrigger ? null : m.Schema, m.Name, out var note);
            if (def is null) { g.Warnings.Add($"{label}: could not find the CREATE header - not scripted"); continue; }
            if (note is not null) g.Warnings.Add($"{label}: {note}");

            var folder = m.Type switch { "P" => Layout.Procedures, "V" => Layout.Views, "TR" => Layout.Triggers, _ => Layout.Functions };
            var path = m.IsDatabaseTrigger ? $"{Layout.Triggers}/_database.{FileSafe(m.Name)}.sql" : Layout.ObjectFile(folder, m.Schema, m.Name);

            var sb = new StringBuilder();
            sb.Append($"SET ANSI_NULLS {(m.AnsiNulls ? "ON" : "OFF")}\nGO\nSET QUOTED_IDENTIFIER {(m.QuotedIdentifier ? "ON" : "OFF")}\nGO\n");
            sb.Append(def.TrimEnd()).Append("\nGO\n");
            if (m.Type == "TR")
            {
                var target = m.IsDatabaseTrigger ? "DATABASE" : Q(m.ParentSchema!, m.ParentName!);
                var trigger = m.IsDatabaseTrigger ? Q(m.Name) : Q(m.Schema, m.Name);
                sb.Append($"{(m.IsDisabled ? "DISABLE" : "ENABLE")} TRIGGER {trigger} ON {target};\nGO\n");
            }
            if (!m.AnsiNulls || !m.QuotedIdentifier) sb.Append("SET ANSI_NULLS ON\nGO\nSET QUOTED_IDENTIFIER ON\nGO\n");
            g.Add(new GenFile(path, Area.Programmables, label, sb.ToString()));
        }

        // ---- keys, indexes, foreign keys, check constraints (one file per table/view per kind)
        bool Included(int objectId, out (string Schema, string Name, string Type) obj) =>
            cat.Objects.TryGetValue(objectId, out obj) && obj.Type is "U" or "V" && !cfg.IsExcluded(obj.Schema, obj.Name);

        foreach (var grp in cat.Indexes.Where(i => i.ParentType is "U" && (i.IsPrimaryKey || i.IsUniqueConstraint)).GroupBy(i => i.ObjectId))
            if (Included(grp.Key, out var o))
                g.Add(new GenFile(Layout.ObjectFile(Area.Keys, o.Schema, o.Name), Area.Keys, $"keys on {Q(o.Schema, o.Name)}",
                    string.Concat(grp.OrderBy(i => i.IsPrimaryKey ? 0 : 1).ThenBy(i => i.Name).Select(i => KeyScript(Q(o.Schema, o.Name), i)))));

        foreach (var grp in cat.Indexes.Where(i => i.ParentType is "U" or "V" && !i.IsPrimaryKey && !i.IsUniqueConstraint).GroupBy(i => i.ObjectId))
            if (Included(grp.Key, out var o))
                g.Add(new GenFile(Layout.ObjectFile(Area.Indexes, o.Schema, o.Name), Area.Indexes, $"indexes on {Q(o.Schema, o.Name)}",
                    string.Concat(grp.OrderBy(i => i.TypeDesc.StartsWith("CLUSTERED") ? 0 : 1).ThenBy(i => i.Name).Select(i => IndexScript(Q(o.Schema, o.Name), i)))));

        foreach (var grp in cat.ForeignKeys.GroupBy(f => f.ParentObjectId))
            if (Included(grp.Key, out var o))
                g.Add(new GenFile(Layout.ObjectFile(Area.ForeignKeys, o.Schema, o.Name), Area.ForeignKeys, $"foreign keys on {Q(o.Schema, o.Name)}",
                    string.Concat(grp.OrderBy(f => f.Name).Select(f => ForeignKeyScript(Q(o.Schema, o.Name), f)))));

        foreach (var grp in cat.Checks.GroupBy(c => c.ParentObjectId))
            if (Included(grp.Key, out var o))
                g.Add(new GenFile(Layout.ObjectFile(Area.CheckConstraints, o.Schema, o.Name), Area.CheckConstraints, $"check constraints on {Q(o.Schema, o.Name)}",
                    string.Concat(grp.OrderBy(c => c.Name).Select(c => CheckScript(Q(o.Schema, o.Name), c)))));

        // ---- reference data
        if (cfg.ReferenceData.Count > 0) RefData.Generate(connectionString, cat, cfg, g);

        // self-check: the signature deploy will compute from each CREATE statement must equal the database's
        foreach (var f in g.Files.Values.Where(f => f.Area is Area.Indexes or Area.Types))
        {
            var notes = new List<string>();
            if (Signatures.Refresh(f.Body, notes, f.RelPath) != f.Body || notes.Count > 0)
                g.Warnings.Add($"{f.RelPath}: the signature read from the CREATE statement differs from the database's - deploy will drop and re-create it whenever this file runs");
        }

        return g;
    }

    static string TypeLabel(string type) => type switch
    {
        "P" => "procedure", "V" => "view", "TR" => "trigger", _ => "function"
    };

    // ---------------------------------------------------------------- types & columns

    public static string TypeSql(string typeSchema, string typeName, bool isUserType, short maxLength, byte precision, byte scale)
    {
        if (isUserType) return Q(typeSchema, typeName);
        var u = typeName.ToUpperInvariant();
        return typeName.ToLowerInvariant() switch
        {
            "nvarchar" or "nchar" => $"{u}({(maxLength == -1 ? "MAX" : (maxLength / 2).ToString())})",
            "varchar" or "char" or "varbinary" or "binary" => $"{u}({(maxLength == -1 ? "MAX" : maxLength.ToString())})",
            "decimal" or "numeric" => $"{u}({precision}, {scale})",
            "datetime2" or "time" or "datetimeoffset" => $"{u}({scale})",
            "float" => precision == 53 ? "FLOAT" : $"FLOAT({precision})",
            _ => u
        };
    }

    static string ColumnDef(ColumnInfo c, string defaultCollation, bool withDefault)
    {
        if (c.ComputedDefinition is not null)
            return $"{Q(c.Name)} AS {c.ComputedDefinition}{(c.IsPersisted ? " PERSISTED" + (c.IsNullable ? "" : " NOT NULL") : "")}";

        var sb = new StringBuilder();
        sb.Append(Q(c.Name)).Append(' ').Append(TypeSql(c.TypeSchema, c.TypeName, c.IsUserType, c.MaxLength, c.Precision, c.Scale));
        if (c.Collation is not null && !c.IsUserType && !c.Collation.Equals(defaultCollation, StringComparison.OrdinalIgnoreCase))
            sb.Append(" COLLATE ").Append(c.Collation);
        if (c.IsIdentity) sb.Append($" IDENTITY({c.Seed}, {c.Increment})");
        if (c.IsRowGuidCol) sb.Append(" ROWGUIDCOL");
        if (c.IsSparse) sb.Append(" SPARSE");
        sb.Append(c.IsNullable ? " NULL" : " NOT NULL");
        if (withDefault && c.DefaultDefinition is not null)
        {
            if (!c.DefaultSystemNamed) sb.Append(" CONSTRAINT ").Append(Q(c.DefaultName!));
            sb.Append(" DEFAULT ").Append(c.DefaultDefinition);
        }
        return sb.ToString();
    }

    static string TableBody(Catalog cat, TableInfo t)
    {
        var name = Q(t.Schema, t.Name);
        var cols = t.Columns.Where(c => c.GeneratedAlwaysType == 0).ToList();
        var sb = new StringBuilder();
        sb.Append($"IF OBJECT_ID({N(name)}, N'U') IS NULL\nBEGIN\n    CREATE TABLE {name}\n    (\n");
        sb.Append(string.Join(",\n", cols.Select(c => "        " + ColumnDef(c, cat.DefaultCollation, true))));
        sb.Append("\n    );\nEND\nGO\n");

        //var added = cols.Where(c => !c.IsIdentity).ToList();
        var added = cols.ToList();
        if (added.Count > 0)
        {
            sb.Append("-- Columns: adds any column missing from an existing table.\n");
            foreach (var c in added)
            {
                if (!c.IsNullable && c.DefaultDefinition is null && c.ComputedDefinition is null)
                    sb.Append("-- NOTE: NOT NULL without a default - this ADD fails on a table that already has rows.\n");
                sb.Append($"IF COL_LENGTH({N(name)}, {N(c.Name)}) IS NULL\n    ALTER TABLE {name} ADD {ColumnDef(c, cat.DefaultCollation, true)};\n");
            }
            sb.Append("GO\n");
        }

        var defaults = cols.Where(c => c.DefaultDefinition is not null).ToList();
        if (defaults.Count > 0)
        {
            sb.Append("-- Defaults: adds any default missing from an existing column.\n");
            foreach (var c in defaults)
            {
                var constraint = c.DefaultSystemNamed ? "" : $"CONSTRAINT {Q(c.DefaultName!)} ";
                sb.Append($"IF NOT EXISTS (SELECT 1 FROM sys.default_constraints WHERE parent_object_id = OBJECT_ID({N(name)}) " +
                          $"AND parent_column_id = COLUMNPROPERTY(OBJECT_ID({N(name)}), {N(c.Name)}, 'ColumnId'))\n" +
                          $"    ALTER TABLE {name} ADD {constraint}DEFAULT {c.DefaultDefinition} FOR {Q(c.Name)};\n");
            }
            sb.Append("GO\n");
        }
        return sb.ToString();
    }

    static string TableTypeBody(Catalog cat, TableTypeInfo tt)
    {
        var name = Q(tt.Schema, tt.Name);
        var objectId = $"(SELECT tt.type_table_object_id FROM sys.table_types tt WHERE tt.user_type_id = TYPE_ID({N(name)}))";
        var sb = new StringBuilder();
        sb.Append("-- A table type cannot be altered: when its columns change it is dropped and re-created, together with\n");
        sb.Append("-- the modules that use it (dbsync deploy re-runs every 02_Programmables file that mentions the type).\n");
        sb.Append($"IF TYPE_ID({N(name)}) IS NOT NULL\n   AND ISNULL(({Catalog.TableTypeSignatureSql(objectId).Replace("\n", "\n        ")}), N'') <> {N(tt.Signature)} {Signatures.Marker}\nBEGIN\n");
        sb.Append($"""
                DECLARE @drop NVARCHAR(MAX) = N'';
                SELECT @drop += N'DROP ' + CASE o.type WHEN 'P' THEN N'PROCEDURE' WHEN 'V' THEN N'VIEW' WHEN 'TR' THEN N'TRIGGER' ELSE N'FUNCTION' END
                              + N' ' + QUOTENAME(SCHEMA_NAME(o.schema_id)) + N'.' + QUOTENAME(o.name) + N';' + NCHAR(10)
                FROM sys.objects o
                WHERE o.object_id IN (SELECT p.object_id FROM sys.parameters p WHERE p.user_type_id = TYPE_ID({N(name)})
                                      UNION SELECT d.referencing_id FROM sys.sql_expression_dependencies d
                                      WHERE d.referenced_class = 6 AND d.referenced_id = TYPE_ID({N(name)}));
                PRINT N'Table type {name.Replace("'", "''")} changed; dropping: ' + @drop;
                EXEC sys.sp_executesql @drop;
                DROP TYPE {name};
            """);
        sb.Append("\nEND\nGO\n");

        var parts = tt.Columns.Select(c => "        " + ColumnDef(c, cat.DefaultCollation, true)).ToList();
        foreach (var ix in cat.Indexes.Where(i => i.ObjectId == tt.TypeTableObjectId).OrderBy(i => i.IndexId))
        {
            var keys = string.Join(", ", ix.Columns.Where(c => c.KeyOrdinal > 0).Select(c => $"{Q(c.Name)}{(c.Descending ? " DESC" : " ASC")}"));
            var kind = ix.TypeDesc.StartsWith("CLUSTERED") ? "CLUSTERED" : "NONCLUSTERED";
            parts.Add(ix.IsPrimaryKey ? $"        PRIMARY KEY {kind} ({keys})"
                : ix.IsUniqueConstraint ? $"        UNIQUE {kind} ({keys})"
                : $"        INDEX {Q(ix.Name)} {kind} ({keys})");
        }
        sb.Append($"IF TYPE_ID({N(name)}) IS NULL\n    CREATE TYPE {name} AS TABLE\n    (\n{string.Join(",\n", parts)}\n    );\nGO\n");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- keys & indexes

    static string IndexOptions(IndexInfo i)
    {
        var opts = new List<string>();
        if (i.IsPadded) opts.Add("PAD_INDEX = ON");
        if (i.FillFactor is > 0 and < 100) opts.Add($"FILLFACTOR = {i.FillFactor}");
        if (i.IgnoreDupKey) opts.Add("IGNORE_DUP_KEY = ON");
        if (i.Compression is not null and not "NONE" && !i.TypeDesc.Contains("COLUMNSTORE")) opts.Add($"DATA_COMPRESSION = {i.Compression}");
        return opts.Count == 0 ? "" : $" WITH ({string.Join(", ", opts)})";
    }

    static string KeyList(IndexInfo i) =>
        string.Join(", ", i.Columns.Where(c => c.KeyOrdinal > 0).OrderBy(c => c.KeyOrdinal).Select(c => $"{Q(c.Name)}{(c.Descending ? " DESC" : " ASC")}"));

    static string KeyScript(string table, IndexInfo i)
    {
        var kind = i.TypeDesc.StartsWith("CLUSTERED") ? "CLUSTERED" : "NONCLUSTERED";
        var constraint = i.IsSystemNamed ? "" : $"CONSTRAINT {Q(i.Name)} ";
        string guard = i.IsPrimaryKey
            ? $"IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID({N(table)}) AND type = 'PK')"
            : i.IsSystemNamed
                ? $"IF NOT EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID({N(table)}) AND i.is_unique_constraint = 1\n" +
                  $"               AND {Catalog.IndexSignatureSql("i").Replace("\n", "\n               ")} = {N(i.Signature)})"
                : $"IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID({N(table)}) AND name = {N(i.Name)})";
        return $"-- {(i.IsPrimaryKey ? "primary key" : "unique constraint")} {(i.IsSystemNamed ? "(system-named)" : Q(i.Name))}\n{guard}\n" +
               $"    ALTER TABLE {table} ADD {constraint}{(i.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE")} {kind} ({KeyList(i)}){IndexOptions(i)};\nGO\n";
    }

    static string IndexScript(string table, IndexInfo i)
    {
        string create;
        if (i.TypeDesc == "CLUSTERED COLUMNSTORE")
            create = $"CREATE CLUSTERED COLUMNSTORE INDEX {Q(i.Name)} ON {table}";
        else if (i.TypeDesc == "NONCLUSTERED COLUMNSTORE")
            create = $"CREATE NONCLUSTERED COLUMNSTORE INDEX {Q(i.Name)} ON {table} ({string.Join(", ", i.Columns.Where(c => c.KeyOrdinal == 0).Select(c => Q(c.Name)))})";
        else
        {
            var include = i.Columns.Where(c => c.KeyOrdinal == 0).Select(c => Q(c.Name)).ToList();
            create = $"CREATE {(i.IsUnique ? "UNIQUE " : "")}{(i.TypeDesc.StartsWith("CLUSTERED") ? "CLUSTERED" : "NONCLUSTERED")} INDEX {Q(i.Name)} ON {table} ({KeyList(i)})" +
                     (include.Count > 0 ? $" INCLUDE ({string.Join(", ", include)})" : "");
        }
        if (i.Filter is not null) create += $" WHERE {i.Filter}";
        create += IndexOptions(i);

        return $"-- index {Q(i.Name)}: dropped and re-created when its definition differs (deploy recomputes the signature from the CREATE INDEX below)\n" +
               $"IF EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID({N(table)}) AND i.name = {N(i.Name)}\n" +
               $"           AND {Catalog.IndexSignatureSql("i").Replace("\n", "\n           ")} <> {N(i.Signature)} {Signatures.Marker})\n" +
               $"    DROP INDEX {Q(i.Name)} ON {table};\n" +
               $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID({N(table)}) AND name = {N(i.Name)})\n" +
               $"    {create};\nGO\n";
    }

    static string ForeignKeyScript(string table, ForeignKeyInfo f)
    {
        var refTable = Q(f.RefSchema, f.RefTable);
        var guard = f.IsSystemNamed
            ? $"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys fk WHERE fk.parent_object_id = OBJECT_ID({N(table)})\n" +
              $"               AND {Catalog.ForeignKeySignatureSql("fk").Replace("\n", "\n               ")} = {N(f.Signature)})"
            : $"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID({N(table)}) AND name = {N(f.Name)})";
        var sb = new StringBuilder();
        sb.Append($"-- foreign key {(f.IsSystemNamed ? "(system-named)" : Q(f.Name))}\n{guard}\n");
        sb.Append($"    ALTER TABLE {table} WITH {(f.IsNotTrusted ? "NOCHECK" : "CHECK")} ADD {(f.IsSystemNamed ? "" : $"CONSTRAINT {Q(f.Name)} ")}");
        sb.Append($"FOREIGN KEY ({string.Join(", ", f.Columns.Select(c => Q(c.Parent)))}) REFERENCES {refTable} ({string.Join(", ", f.Columns.Select(c => Q(c.Referenced)))})");
        if (f.DeleteAction != "NO_ACTION") sb.Append(" ON DELETE ").Append(f.DeleteAction.Replace('_', ' '));
        if (f.UpdateAction != "NO_ACTION") sb.Append(" ON UPDATE ").Append(f.UpdateAction.Replace('_', ' '));
        if (f.NotForReplication) sb.Append(" NOT FOR REPLICATION");
        sb.Append(";\n");
        if (f.IsDisabled && !f.IsSystemNamed) sb.Append($"ALTER TABLE {table} NOCHECK CONSTRAINT {Q(f.Name)};\n");
        sb.Append("GO\n");
        return sb.ToString();
    }

    static string CheckScript(string table, CheckInfo c)
    {
        var guard = c.IsSystemNamed
            ? $"IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID({N(table)}) AND definition = {N(c.Definition)})"
            : $"IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID({N(table)}) AND name = {N(c.Name)})";
        var sb = new StringBuilder();
        sb.Append($"-- check constraint {(c.IsSystemNamed ? "(system-named)" : Q(c.Name))}\n{guard}\n");
        sb.Append($"    ALTER TABLE {table} WITH {(c.IsNotTrusted ? "NOCHECK" : "CHECK")} ADD {(c.IsSystemNamed ? "" : $"CONSTRAINT {Q(c.Name)} ")}CHECK {c.Definition};\n");
        if (c.IsDisabled && !c.IsSystemNamed) sb.Append($"ALTER TABLE {table} NOCHECK CONSTRAINT {Q(c.Name)};\n");
        sb.Append("GO\n");
        return sb.ToString();
    }
}
