using System.Text.Json;
using System.Text.Json.Serialization;

namespace DbSync;

public enum Area
{
    Schemas, Types, Sequences, Tables, Synonyms,
    Programmables,
    Dml,
    Keys, Indexes, ForeignKeys, CheckConstraints,
    DataFixations
}

/// <param name="Managed">Files in this folder are generated from database objects (pull/extract own them).</param>
/// <param name="RunOnce">Deploy runs each file exactly once per database (otherwise: whenever its content changes).</param>
/// <param name="ManualRegion">Files have a generated section and a hand-written section that dbsync preserves.</param>
public sealed record FolderSpec(Area Area, string RelPath, bool Managed, bool RunOnce, bool ManualRegion);

public static class Layout
{
    public const string ConfigFileName = "dbsync.json";
    public const string WorkDir = ".dbsync";

    /// <summary>Deployment order. Everything inside a folder runs in path order, except 02_Programmables (dependency order).</summary>
    public static readonly FolderSpec[] Folders =
    [
        new(Area.Schemas, "01_ddl/01_Schemas", true, false, false),
        new(Area.Types, "01_ddl/02_Types", true, false, false),
        new(Area.Sequences, "01_ddl/03_Sequences", true, false, false),
        new(Area.Tables, "01_ddl/04_Tables", true, false, true),
        new(Area.Synonyms, "01_ddl/05_Synonyms", true, false, false),
        new(Area.Programmables, "02_Programmables", true, false, false),
        new(Area.Dml, "03_Dml", false, false, false),
        new(Area.Keys, "04_design/01_Keys", true, false, true),
        new(Area.Indexes, "04_design/02_Indexes", true, false, true),
        new(Area.ForeignKeys, "04_design/03_ForeignKeys", true, false, true),
        new(Area.CheckConstraints, "04_design/04_CheckConstraints", true, false, true),
        new(Area.DataFixations, "05_data_fixations", false, true, false),
    ];

    public const string Functions = "02_Programmables/01_Functions";
    public const string Views = "02_Programmables/02_Views";
    public const string Procedures = "02_Programmables/03_StoredProcedures";
    public const string Triggers = "02_Programmables/04_Triggers";

    public static FolderSpec Folder(Area area) => Folders.First(f => f.Area == area);

    public static string ObjectFile(Area area, string schema, string name) =>
        $"{Folder(area).RelPath}/{SqlText.FileSafe(schema)}.{SqlText.FileSafe(name)}.sql";

    public static string ObjectFile(string folder, string schema, string name) =>
        $"{folder}/{SqlText.FileSafe(schema)}.{SqlText.FileSafe(name)}.sql";

    /// <summary>Finds the folder a repo-relative path (forward slashes) belongs to.</summary>
    public static FolderSpec? FolderOf(string relPath) =>
        Folders.FirstOrDefault(f => relPath.StartsWith(f.RelPath + "/", StringComparison.OrdinalIgnoreCase));

    public static int FolderIndex(string relPath)
    {
        for (int i = 0; i < Folders.Length; i++)
            if (relPath.StartsWith(Folders[i].RelPath + "/", StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}

public sealed class ReferenceDataTable
{
    /// <summary>schema.table</summary>
    public string Table { get; set; } = "";

    /// <summary>"insert-missing" (default): only inserts rows whose key is missing. "upsert": also updates changed rows. Rows are never deleted.</summary>
    public string Mode { get; set; } = "insert-missing";

    /// <summary>Columns that identify a row. Defaults to the primary key.</summary>
    public List<string>? KeyColumns { get; set; }

    /// <summary>Columns never written by the generated script (e.g. values customers edit per tenant).</summary>
    public List<string>? IgnoreColumns { get; set; }

    public int MaxRows { get; set; } = 5000;
}

public sealed class DbSyncConfig
{
    /// <summary>Wildcard patterns on schema.name; matching objects are never extracted, compared or written.</summary>
    public List<string> Exclude { get; set; } = [];

    public List<ReferenceDataTable> ReferenceData { get; set; } = [];

    public int CommandTimeoutSeconds { get; set; } = 600;

    static readonly string[] AlwaysExcluded =
        ["dbsync.*", "dbo.SchemaVersions", "dbo.sysdiagrams", "dbo.fn_diagramobjects", "dbo.sp_*diagram*", "dbo.sp_upgraddiagrams"];

    public bool IsExcluded(string schema, string name)
    {
        var full = schema + "." + name;
        return AlwaysExcluded.Any(p => SqlText.WildcardMatch(full, p)) || Exclude.Any(p => SqlText.WildcardMatch(full, p));
    }

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static DbSyncConfig Load(string root)
    {
        var path = Path.Combine(root, Layout.ConfigFileName);
        if (!File.Exists(path))
            throw new UserException($"{Layout.ConfigFileName} not found in '{root}'. Pass --path pointing at the TenantDatabase folder.");
        return JsonSerializer.Deserialize<DbSyncConfig>(File.ReadAllText(path), JsonOptions) ?? new DbSyncConfig();
    }
}

public sealed class UserException(string message) : Exception(message);
