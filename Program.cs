using Microsoft.Data.SqlClient;

namespace DbSync;

public static class Program
{
    public const string Version = "1.1.0";

    const string Usage = """
        dbsync - keeps Database/TenantDatabase and a SQL Server database in sync

        usage: dbsync <command> [options]

        commands
          extract    Write every object from the database into the folder (one-time bootstrap).
          pull       Downmerge: write objects changed directly in the database into the folder.
                     Files changed in the repo since the last deploy are never overwritten.
          check      Report drift between the database and the folder. Exit code 1 when the
                     database has changes the folder does not.
          baseline   Record every script as already deployed (adopting an existing database).
          deploy     Run new/changed scripts with DbUp (05_data_fixations: once per database).
          resolve <script>...
                     After merging a conflict into the repo file: record (in _resolved/, committed
                     with the script) that the file includes the current database version, so
                     pull/check stop reporting the conflict and deploy applies the merged file.
                     <script> is a path or schema.name; * wildcards allowed. Reads the database only.

        options
          --connection <cs>       Connection string (or set DBSYNC_CONNECTION).
          --path <dir>            The TenantDatabase folder (default: current directory).
          --dry-run               pull/deploy/resolve: show what would happen, change nothing.
          --force                 extract: overwrite a non-empty folder. baseline: ignore mismatches.
          --skip-drift-check      deploy: overwrite objects that were changed in the database.
          --rerun-all             deploy: run every re-runnable script, changed or not.
          --accept-changed-once   deploy: record edited run-once scripts without running them.
          --transaction-per-script  deploy: commit each script separately. Default: the whole deploy is one
                                  transaction - any failure rolls everything back.

        exit codes: 0 ok, 1 drift found, 2 pull conflicts, 3 deploy blocked by drift,
                    4 usage/configuration error, 5 deploy failed
        """;

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Console.WriteLine(Usage); return args.Length == 0 ? 4 : 0; }
            if (args[0] is "--version") { Console.WriteLine(Version); return 0; }

            var command = args[0].ToLowerInvariant();
            var (options, targets) = ParseOptions(args.Skip(1).ToArray());
            if (targets.Count > 0 && command != "resolve") throw new UserException($"Unexpected argument '{targets[0]}'.");
            var root = Path.GetFullPath(options.GetValueOrDefault("path") ?? Directory.GetCurrentDirectory());
            var cs = options.GetValueOrDefault("connection") ?? Environment.GetEnvironmentVariable("DBSYNC_CONNECTION")
                     ?? throw new UserException("No connection string: pass --connection or set DBSYNC_CONNECTION.");
            cs = WithAppName(cs);
            var cfg = DbSyncConfig.Load(root);
            bool Flag(string name) => options.ContainsKey(name);

            Console.WriteLine($"dbsync {Version} | {command} | folder {root} | {Describe(cs)}");
            return command switch
            {
                "extract" => SyncCommands.Extract(root, cs, cfg, Flag("force")),
                "pull" => SyncCommands.Pull(root, cs, cfg, Flag("dry-run")),
                "check" => SyncCommands.Check(root, cs, cfg),
                "baseline" => SyncCommands.Baseline(root, cs, cfg, Flag("force")),
                "resolve" => SyncCommands.Resolve(root, cs, cfg, targets, Flag("dry-run")),
                "deploy" => Deployer.Deploy(root, cs, cfg, new DeployOptions
                {
                    DryRun = Flag("dry-run"),
                    SkipDriftCheck = Flag("skip-drift-check"),
                    RerunAll = Flag("rerun-all"),
                    AcceptChangedOnce = Flag("accept-changed-once"),
                    PerScriptTransaction = Flag("transaction-per-script"),
                }),
                _ => throw new UserException($"Unknown command '{args[0]}'. Run 'dbsync --help'."),
            };
        }
        catch (UserException ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            return 4;
        }
        catch (SqlException ex)
        {
            Console.Error.WriteLine("SQL ERROR: " + ex.Message);
            return 4;
        }
    }

    static readonly HashSet<string> ValueOptions = ["connection", "path"];
    static readonly HashSet<string> FlagOptions = ["dry-run", "force", "skip-drift-check", "rerun-all", "accept-changed-once", "transaction-per-script"];

    static (Dictionary<string, string?> Options, List<string> Positional) ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) { positional.Add(args[i]); continue; }
            var name = args[i][2..];
            string? value = null;
            var eq = name.IndexOf('=');
            if (eq >= 0) { value = name[(eq + 1)..]; name = name[..eq]; }
            if (ValueOptions.Contains(name))
            {
                if (value is null)
                {
                    if (i + 1 >= args.Length) throw new UserException($"--{name} needs a value.");
                    value = args[++i];
                }
                result[name] = value;
            }
            else if (FlagOptions.Contains(name)) result[name] = null;
            else throw new UserException($"Unknown option '--{name}'.");
        }
        return (result, positional);
    }

    static string WithAppName(string cs)
    {
        var b = new SqlConnectionStringBuilder(cs);
        if (string.IsNullOrEmpty(b.ApplicationName) || b.ApplicationName == "Core Microsoft SqlClient Data Provider") b.ApplicationName = "dbsync";
        return b.ConnectionString;
    }

    /// <summary>Server and database only - never print credentials.</summary>
    static string Describe(string cs)
    {
        var b = new SqlConnectionStringBuilder(cs);
        return $"server {b.DataSource} | database {b.InitialCatalog}";
    }
}
