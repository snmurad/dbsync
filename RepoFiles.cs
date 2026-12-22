using System.Text;

namespace DbSync;

/// <summary>A .sql file in the repo folder.</summary>
public sealed class RepoFile
{
    public required string RelPath { get; init; }
    public required FolderSpec Folder { get; init; }
    public required string Content { get; init; }
    /// <summary>The part dbsync compares with the database (generated section, or whole file).</summary>
    public required string Body { get; init; }
    /// <summary>Hand-written section of a manual-region file (null when the file has none).</summary>
    public string? Manual { get; init; }
    /// <summary>Hand-written section that runs before the generated one (renames); null when absent.</summary>
    public string? ManualBefore { get; init; }
    public bool MissingMarkers { get; init; }

    public string FileHash => _fileHash ??= SqlText.Hash(Content);
    public string BodyHash => _bodyHash ??= SqlText.Hash(Body);
    string? _fileHash, _bodyHash;
}

public static class RepoFiles
{
    const string GenStart = "-- <dbsync:generated>";
    const string GenEnd = "-- </dbsync:generated>";
    const string ManStart = "-- <dbsync:manual>";
    const string ManEnd = "-- </dbsync:manual>";
    const string PreStart = "-- <dbsync:manual-before>";
    const string PreEnd = "-- </dbsync:manual-before>";

    static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    /// <summary>All .sql files under the known folders, keyed by forward-slash relative path.</summary>
    public static Dictionary<string, RepoFile> Load(string root)
    {
        var result = new Dictionary<string, RepoFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Layout.Folders)
        {
            var dir = Path.Combine(root, folder.RelPath);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.sql", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                result[rel] = Parse(rel, folder, File.ReadAllText(file));
            }
        }
        return result;
    }

    public static List<string> StrayFiles(string root)
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateFiles(root, "*.sql", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(rel => Layout.FolderOf(rel) is null && !rel.StartsWith(Layout.WorkDir + "/"))
            .ToList();
    }

    public static RepoFile Parse(string relPath, FolderSpec folder, string content)
    {
        if (!folder.ManualRegion)
            return new RepoFile { RelPath = relPath, Folder = folder, Content = content, Body = content };

        var text = SqlText.Normalize(content);
        int gs = IndexOfLine(text, GenStart), ge = IndexOfLine(text, GenEnd);
        int ms = IndexOfLine(text, ManStart), me = IndexOfLine(text, ManEnd);
        if (gs < 0 || ge < gs)
            return new RepoFile { RelPath = relPath, Folder = folder, Content = content, Body = content, MissingMarkers = true };

        var body = text[(gs + GenStart.Length + 1)..ge];
        string? manual = ms >= 0 && me > ms ? text[(ms + ManStart.Length + 1)..me] : null;
        int ps = IndexOfLine(text, PreStart), pe = IndexOfLine(text, PreEnd);
        string? before = ps >= 0 && pe > ps ? text[(ps + PreStart.Length + 1)..pe] : null;
        return new RepoFile { RelPath = relPath, Folder = folder, Content = content, Body = body, Manual = manual, ManualBefore = before };
    }

    static int IndexOfLine(string text, string line)
    {
        int i = 0;
        while ((i = text.IndexOf(line, i, StringComparison.Ordinal)) >= 0)
        {
            bool startOk = i == 0 || text[i - 1] == '\n';
            int end = i + line.Length;
            bool endOk = end == text.Length || text[end] == '\n';
            if (startOk && endOk) return i;
            i = end;
        }
        return -1;
    }

    /// <summary>Full file text for a generated file, keeping an existing manual section.</summary>
    public static string Compose(GenFile g, string? existingManual, string? existingBefore)
    {
        var folder = Layout.Folder(g.Area);
        var body = SqlText.Normalize(g.Body);
        if (!folder.ManualRegion) return body;

        var manual = existingManual is not null ? SqlText.Normalize(existingManual) : DefaultManual(g.Area);
        var before = existingBefore is not null ? SqlText.Normalize(existingBefore) : DefaultBefore(g.Area);
        var sb = new StringBuilder();
        sb.Append($"-- dbsync: {g.Label}\n");
        sb.Append("-- The generated section is rewritten by 'dbsync pull'. Put hand-written changes in the manual sections;\n");
        sb.Append("-- they must be re-runnable (guard them with IF EXISTS / IF NOT EXISTS) and dbsync never touches them.\n");
        sb.Append(PreStart).Append('\n').Append(before).Append(PreEnd).Append("\n\n");
        sb.Append(GenStart).Append('\n').Append(body).Append(GenEnd).Append("\n\n");
        sb.Append(ManStart).Append('\n').Append(manual).Append(ManEnd).Append('\n');
        return sb.ToString();
    }

    static string DefaultBefore(Area area) => area == Area.Tables
        ? "-- Runs BEFORE the generated section - for renames (sp_rename) that must happen before columns are checked.\n"
        : "-- Runs BEFORE the generated section - for renaming an index/constraint before it is checked.\n";

    static string DefaultManual(Area area) => area == Area.Tables
        ? "-- e.g. ALTER COLUMN type/nullability changes, DROP COLUMN, backfills - each guarded so it can run again (renames go in manual-before).\n"
        : "-- e.g. dropping or renaming an index/constraint - guarded so it can run again.\n";

    /// <summary>Writes with CRLF and a UTF-8 BOM (what SSMS expects); skips the write when nothing changed.</summary>
    public static bool Write(string root, string relPath, string normalizedContent)
    {
        var path = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
        var crlf = normalizedContent.Replace("\n", "\r\n");
        if (File.Exists(path) && File.ReadAllText(path) == crlf) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, crlf, Utf8Bom);
        return true;
    }

    public static void Delete(string root, string relPath)
    {
        var path = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(path)) File.Delete(path);
    }
}
