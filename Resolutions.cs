using System.Text.Json;

namespace DbSync;

/// <summary>One database version of an object that a developer has merged into the repo file.</summary>
public sealed class ResolvedServerVersion
{
    /// <summary>BodyHash of what dbsync generated from the database when 'resolve' ran.</summary>
    public string Hash { get; set; } = "";
    /// <summary>The database 'resolve' read it from - for reviewers only, never used for matching.</summary>
    public string? Database { get; set; }
    public DateTime ResolvedOn { get; set; }
}

/// <summary>
/// A committed record that a conflict was resolved: "this exact repo file (FileHash) includes these exact
/// database versions (ServerVersions)". While both still match, the conflict is treated as a pending repo
/// change, so the deploy may overwrite the database version. Any later edit to the file, or any further
/// change in the database, stops it matching and the conflict is reported again.
/// </summary>
public sealed class Resolution
{
    /// <summary>The script path, for reviewers. Matching uses the resolution file's own path.</summary>
    public string Script { get; set; } = "";
    public string FileHash { get; set; } = "";
    public List<ResolvedServerVersion> ServerVersions { get; set; } = [];

    public bool MatchesFile(RepoFile r) => string.Equals(r.FileHash, FileHash, StringComparison.OrdinalIgnoreCase);

    public bool Accepts(RepoFile r, GenFile g) =>
        MatchesFile(r) && ServerVersions.Any(v => string.Equals(v.Hash, g.BodyHash, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The _resolved folder: one JSON file per script, mirroring its path (_resolved/02_Programmables/.../dbo.X.sql.json).
/// It is committed with the PR so reviewers see the decision and the pipeline's deploy can honour it.
/// (.dbsync/ is git-ignored scratch space and must never hold anything the pipeline needs.)
/// </summary>
public static class Resolutions
{
    public const string Folder = "_resolved";

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string FileFor(string scriptRelPath) => $"{Folder}/{scriptRelPath}.json";

    /// <summary>Resolutions keyed by script path (forward slashes).</summary>
    public static Dictionary<string, Resolution> Load(string root)
    {
        var result = new Dictionary<string, Resolution>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.Combine(root, Folder);
        if (!Directory.Exists(dir)) return result;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
            var script = rel[..^".json".Length];
            Resolution? res;
            try { res = JsonSerializer.Deserialize<Resolution>(File.ReadAllText(file), JsonOptions); }
            catch (JsonException ex) { throw new UserException($"{Folder}/{rel} is not valid JSON: {ex.Message}"); }
            if (res is null || string.IsNullOrWhiteSpace(res.FileHash) || res.ServerVersions.Count == 0)
                throw new UserException($"{Folder}/{rel} is incomplete (needs fileHash and at least one serverVersions entry). Delete it and run 'dbsync resolve' again.");
            result[script] = res;
        }
        return result;
    }

    public static void Save(string root, string scriptRelPath, Resolution res)
    {
        res.Script = scriptRelPath;
        var path = Path.Combine(root, FileFor(scriptRelPath).Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(res, JsonOptions).Replace("\r\n", "\n") + "\n");
    }

    public static void Delete(string root, string scriptRelPath)
    {
        var path = Path.Combine(root, FileFor(scriptRelPath).Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(path)) File.Delete(path);
        // tidy empty folders up to (not including) _resolved itself
        var stop = Path.GetFullPath(Path.Combine(root, Folder));
        for (var d = Path.GetDirectoryName(path); d is not null && Path.GetFullPath(d).Length > stop.Length; d = Path.GetDirectoryName(d))
        {
            if (Directory.EnumerateFileSystemEntries(d).Any()) break;
            Directory.Delete(d);
        }
    }

    /// <summary>
    /// A resolution is dead once its script is gone or has been edited since: it can never match again.
    /// "Already deployed here" is deliberately NOT a reason to delete - another environment (Live) may still need it.
    /// </summary>
    public static List<string> Dead(Dictionary<string, Resolution> resolutions, Dictionary<string, RepoFile> repo) =>
        resolutions.Where(kv => !repo.TryGetValue(kv.Key, out var r) || !kv.Value.MatchesFile(r))
                   .Select(kv => kv.Key).Order(StringComparer.OrdinalIgnoreCase).ToList();
}
