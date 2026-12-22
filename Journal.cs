using System.Data;
using DbUp.Engine;
using Microsoft.Data.SqlClient;

namespace DbSync;

/// <summary>Latest journal row for a script path.</summary>
public sealed record JournalEntry(string ScriptPath, string FileHash, string? ObjectHash, DateTime AppliedOn, string Action);

/// <summary>
/// dbsync.DeployJournal lives in each target database. One row per execution:
/// FileHash = hash of the script as deployed, ObjectHash = hash of what dbsync generated from the
/// database right after the deploy. Together they tell "changed in the repo" apart from "changed in the database".
/// </summary>
public static class Journal
{
    public const string Table = "[dbsync].[DeployJournal]";

    public static readonly string EnsureSql = $"""
        IF SCHEMA_ID(N'dbsync') IS NULL EXEC(N'CREATE SCHEMA [dbsync]');
        IF OBJECT_ID(N'{Table}', N'U') IS NULL
        BEGIN
            CREATE TABLE {Table}
            (
                [Id]          INT IDENTITY(1, 1) NOT NULL CONSTRAINT [PK_DeployJournal] PRIMARY KEY CLUSTERED,
                [ScriptPath]  NVARCHAR(400) NOT NULL,
                [FileHash]    CHAR(64) NOT NULL,
                [ObjectHash]  CHAR(64) NULL,
                [Action]      VARCHAR(20) NOT NULL,
                [AppliedOn]   DATETIME2(3) NOT NULL CONSTRAINT [DF_DeployJournal_AppliedOn] DEFAULT (SYSUTCDATETIME()),
                [AppliedBy]   NVARCHAR(128) NOT NULL CONSTRAINT [DF_DeployJournal_AppliedBy] DEFAULT (SUSER_SNAME()),
                [ToolVersion] VARCHAR(20) NULL
            );
            CREATE INDEX [IX_DeployJournal_ScriptPath] ON {Table} ([ScriptPath], [Id]);
        END
        """;

    public static void Ensure(string connectionString)
    {
        using var cn = new SqlConnection(connectionString);
        cn.Open();
        using var cmd = new SqlCommand(EnsureSql, cn);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Latest row per script, or null when the journal table does not exist yet.</summary>
    public static Dictionary<string, JournalEntry>? ReadLatest(string connectionString)
    {
        using var cn = new SqlConnection(connectionString);
        cn.Open();
        using (var probe = new SqlCommand($"SELECT OBJECT_ID(N'{Table}', N'U')", cn))
            if (probe.ExecuteScalar() is DBNull or null) return null;

        var result = new Dictionary<string, JournalEntry>(StringComparer.OrdinalIgnoreCase);
        using var cmd = new SqlCommand($"""
            SELECT j.ScriptPath, j.FileHash, j.ObjectHash, j.AppliedOn, j.Action
            FROM {Table} j
            WHERE j.Id = (SELECT MAX(x.Id) FROM {Table} x WHERE x.ScriptPath = j.ScriptPath)
            """, cn);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result[r.GetString(0)] = new JournalEntry(r.GetString(0), r.GetString(1).Trim(), r.IsDBNull(2) ? null : r.GetString(2).Trim(), r.GetDateTime(3), r.GetString(4));
        return result;
    }

    public static void Insert(SqlConnection cn, SqlTransaction? tx, string path, string fileHash, string? objectHash, string action)
    {
        using var cmd = new SqlCommand($"INSERT INTO {Table} (ScriptPath, FileHash, ObjectHash, Action, ToolVersion) VALUES (@p, @f, @o, @a, @v)", cn, tx);
        cmd.Parameters.AddWithValue("@p", path);
        cmd.Parameters.AddWithValue("@f", fileHash);
        cmd.Parameters.AddWithValue("@o", (object?)objectHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@a", action);
        cmd.Parameters.AddWithValue("@v", Program.Version);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Records the post-deploy object hashes on the latest row of each script.</summary>
    public static void UpdateObjectHashes(string connectionString, IReadOnlyDictionary<string, string?> objectHashes)
    {
        if (objectHashes.Count == 0) return;
        using var cn = new SqlConnection(connectionString);
        cn.Open();
        using var tx = cn.BeginTransaction();
        foreach (var (path, hash) in objectHashes)
        {
            using var cmd = new SqlCommand($"""
                UPDATE {Table} SET ObjectHash = @o
                WHERE Id = (SELECT MAX(Id) FROM {Table} WHERE ScriptPath = @p)
                """, cn, tx);
            cmd.Parameters.AddWithValue("@p", path);
            cmd.Parameters.AddWithValue("@o", (object?)hash ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}

/// <summary>
/// DbUp journal adapter. dbsync decides which scripts run (by hash) before DbUp starts, so
/// GetExecutedScripts returns nothing. Each script is recorded on the same connection and inside the
/// same transaction as the script itself, so a rolled-back deploy leaves no journal rows behind.
/// </summary>
public sealed class DbUpJournal(IReadOnlyDictionary<string, string> fileHashes, IReadOnlySet<string> acceptedOnly) : IJournal
{
    public List<string> Executed { get; } = [];

    public string[] GetExecutedScripts() => [];

    public void StoreExecutedScript(SqlScript script, Func<IDbCommand> dbCommandFactory)
    {
        using var cmd = dbCommandFactory();
        cmd.CommandText = $"INSERT INTO {Journal.Table} (ScriptPath, FileHash, ObjectHash, Action, ToolVersion) VALUES (@p, @f, NULL, @a, @v)";
        Add(cmd, "@p", script.Name);
        Add(cmd, "@f", fileHashes[script.Name]);
        Add(cmd, "@a", acceptedOnly.Contains(script.Name) ? "accepted" : "executed");
        Add(cmd, "@v", Program.Version);
        cmd.ExecuteNonQuery();
        Executed.Add(script.Name);
    }

    public void EnsureTableExistsAndIsLatestVersion(Func<IDbCommand> dbCommandFactory) { }

    static void Add(IDbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
