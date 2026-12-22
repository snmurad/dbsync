using DbUp;
using DbUp.Engine;
using DbUp.Support;
using Microsoft.Data.SqlClient;

namespace DbSync;

public sealed class DeployOptions
{
    public bool DryRun;
    public bool SkipDriftCheck;
    public bool RerunAll;
    public bool AcceptChangedOnce;
    /// <summary>Default false: the whole deploy is one transaction (all or nothing).</summary>
    public bool PerScriptTransaction;
}

/// <summary>Deploys the folder to a database with DbUp: run-once scripts once, everything else when its content changes.</summary>
public static class Deployer
{
    public static int Deploy(string root, string cs, DbSyncConfig cfg, DeployOptions opt)
    {
        foreach (var stray in RepoFiles.StrayFiles(root))
            Console.WriteLine($"! {stray} is outside the known folders and is ignored");

        var repo = RepoFiles.Load(root);
        Console.WriteLine($"{repo.Count} scripts in {root}");

        if (!opt.DryRun) Journal.Ensure(cs);
        var journal = Journal.ReadLatest(cs) ?? new Dictionary<string, JournalEntry>(StringComparer.OrdinalIgnoreCase);

        // ---- 1. decide what runs
        var toRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var accepted = new List<RepoFile>();
        var errors = new List<string>();
        foreach (var r in repo.Values)
        {
            journal.TryGetValue(r.RelPath, out var j);
            if (r.Folder.RunOnce)
            {
                if (j is null) toRun.Add(r.RelPath);
                else if (j.FileHash != r.FileHash)
                {
                    if (opt.AcceptChangedOnce) accepted.Add(r);
                    else errors.Add($"{r.RelPath} already ran on {j.AppliedOn:yyyy-MM-dd} and has since been edited. Run-once scripts must not change - " +
                                    "add a new script instead, or pass --accept-changed-once to record the new version without running it.");
                }
            }
            else if (j is null || j.FileHash != r.FileHash || opt.RerunAll) toRun.Add(r.RelPath);
        }
        if (errors.Count > 0) { errors.ForEach(e => Console.WriteLine("ERROR: " + e)); return 4; }

        ExpandDependents(repo, toRun);

        if (toRun.Count == 0 && accepted.Count == 0)
        {
            Console.WriteLine("Nothing to deploy - the database is up to date with the folder.");
            return 0;
        }

        // ---- 2. drift gate: never overwrite a change someone made directly in the database
        GenResult? gen = null;
        if (!opt.SkipDriftCheck)
        {
            Console.WriteLine("Checking the database for drift on the objects about to be deployed...");
            gen = Generator.Generate(Catalog.Read(cs, cfg.CommandTimeoutSeconds), cfg, cs);
            var resolutions = Resolutions.Load(root);
            var drift = new List<string>();
            var overriding = new List<string>();
            foreach (var path in toRun)
            {
                var r = repo[path];
                if (!Analysis.IsManaged(r, gen) || !gen.Files.TryGetValue(path, out var g)) continue;   // object not in the database: nothing to lose
                if (g.BodyHash == r.BodyHash) continue;                                              // database already matches the file
                journal.TryGetValue(path, out var j);
                string? reason = null;
                if (j is null) reason = "exists in the database but was never deployed by dbsync";
                else if (j.ObjectHash is not null && j.ObjectHash != g.BodyHash) reason = $"changed in the database since {j.AppliedOn:yyyy-MM-dd HH:mm} UTC";
                if (reason is null) continue;

                // a committed resolution for exactly this file and this database version allows the overwrite
                resolutions.TryGetValue(path, out var res);
                if (res is not null && res.Accepts(r, g)) { overriding.Add(path); continue; }
                var hint = res is null ? $"no {Resolutions.FileFor(path)} - was it committed?"
                         : !res.MatchesFile(r) ? "its resolution is stale: the script was edited after 'dbsync resolve' - resolve it again"
                         : "its resolution is for another version: the object changed in the database again after 'dbsync resolve'";
                drift.Add($"{path}  ({reason}; {hint})");
            }
            if (drift.Count > 0)
            {
                Console.WriteLine($"\nDEPLOY BLOCKED: {drift.Count} object(s) were changed directly in the database and this deploy would overwrite them:");
                drift.Order().ToList().ForEach(d => Console.WriteLine("  " + d));
                Console.WriteLine("\nRun 'dbsync pull' against this database. Merge each conflict into the repo file, run 'dbsync resolve <script>', " +
                                  $"commit the script with its {Resolutions.Folder}/ file, and deploy again (or pass --skip-drift-check to overwrite).");
                return 3;
            }
            if (overriding.Count > 0)
            {
                Console.WriteLine($"\nResolved conflicts - the merged repo version replaces the database version ({overriding.Count}):");
                overriding.Order(StringComparer.OrdinalIgnoreCase).ToList().ForEach(p => Console.WriteLine("  R " + p));
            }
        }

        // ---- 3. order
        var ordered = Order(repo, toRun);
        Console.WriteLine($"\n{ordered.Count} script(s) to run{(accepted.Count > 0 ? $", {accepted.Count} run-once script(s) to accept without running" : "")}:");
        foreach (var r in ordered) Console.WriteLine($"  {(journal.ContainsKey(r.RelPath) ? "~" : "+")} {r.RelPath}");
        foreach (var r in accepted) Console.WriteLine($"  = {r.RelPath} (accepted, not run)");
        Console.WriteLine(opt.PerScriptTransaction
            ? "Transaction mode: one transaction per script (a failure leaves the scripts before it applied)."
            : "Transaction mode: one transaction for the whole deploy (a failure rolls everything back).");

        if (!opt.PerScriptTransaction)
        {
            var problems = TransactionProblems(ordered);
            if (problems.Count > 0)
            {
                Console.WriteLine("\nERROR: these scripts cannot run inside the single deploy transaction:");
                problems.ForEach(p => Console.WriteLine("  " + p));
                Console.WriteLine("Remove the transaction statements (the deploy already wraps everything in one transaction), " +
                                  "or deploy with --transaction-per-script.");
                return 4;
            }
        }
        if (opt.DryRun) { Console.WriteLine("\nDry run - nothing was executed."); return 0; }

        // ---- 4. run
        using var lockConnection = AcquireDeployLock(cs);

        var notes = new List<string>();
        var scripts = ordered.Select(r => new SqlScript(
            r.RelPath,
            r.Folder.Area is Area.Indexes or Area.Types ? Signatures.Refresh(r.Content, notes, r.RelPath) : r.Content,
            new SqlScriptOptions { ScriptType = ScriptType.RunOnce })).ToList();
        // accepted run-once scripts are journaled inside the same transaction, without running their SQL
        scripts.AddRange(accepted.Select(r => new SqlScript(r.RelPath, $"PRINT N'{r.RelPath.Replace("'", "''")}: accepted without running';",
            new SqlScriptOptions { ScriptType = ScriptType.RunOnce })));
        for (int i = 0; i < scripts.Count; i++) scripts[i].SqlScriptOptions.RunGroupOrder = i;
        notes.ForEach(n => Console.WriteLine("! " + n));
        var dbupJournal = new DbUpJournal(
            ordered.Concat(accepted).ToDictionary(r => r.RelPath, r => r.FileHash, StringComparer.OrdinalIgnoreCase),
            accepted.Select(r => r.RelPath).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var builder = DeployChanges.To.SqlDatabase(cs)
            .WithScripts(scripts)
            .WithScriptSorter(s => s.OrderBy(x => x.SqlScriptOptions.RunGroupOrder))
            .JournalTo(dbupJournal)
            .WithVariablesDisabled()
            .WithExecutionTimeout(TimeSpan.FromSeconds(cfg.CommandTimeoutSeconds))
            .LogToConsole();
        builder = opt.PerScriptTransaction ? builder.WithTransactionPerScript() : builder.WithTransaction();
        var result = builder.Build().PerformUpgrade();

        // ---- 5. record what each deployed object now looks like in the database
        var executed = !opt.PerScriptTransaction && !result.Successful ? [] : dbupJournal.Executed;
        if (executed.Count > 0)
        {
            var after = Generator.Generate(Catalog.Read(cs, cfg.CommandTimeoutSeconds), cfg, cs);
            var hashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in executed)
                if (Analysis.IsManaged(repo[path], after)) hashes[path] = after.Files.TryGetValue(path, out var g) ? g.BodyHash : null;
            Journal.UpdateObjectHashes(cs, hashes);
        }

        if (!result.Successful)
        {
            Console.WriteLine($"\nDEPLOY FAILED in {result.ErrorScript?.Name}: {result.Error?.Message}");
            Console.WriteLine(!opt.PerScriptTransaction
                ? "The whole deploy was rolled back - nothing was committed. Fix the script and deploy again."
                : $"{executed.Count} script(s) before it were applied and journaled; fix the script and deploy again to continue.");
            return 5;
        }
        Console.WriteLine($"\nDeploy succeeded: {executed.Count} script(s) applied.");
        return 0;
    }

    /// <summary>
    /// Statements that break an all-or-nothing deploy: transaction control (a ROLLBACK inside a script would
    /// end the deploy transaction) and statements SQL Server refuses inside a user transaction.
    /// Batches that create a procedure, function, trigger or view are skipped, in any folder: their own
    /// BEGIN TRAN/COMMIT/ROLLBACK is part of the module's body - stored, not executed, by the deploy.
    /// </summary>
    static List<string> TransactionProblems(IEnumerable<RepoFile> files)
    {
        var problems = new List<string>();
        foreach (var f in files)
        {
            var words = Signatures.SplitBatches(f.Content)
                .Select(b => SqlText.Lex(b).Where(t => !t.IsTrivia).ToList())
                .Where(b => !IsModuleBatch(b))
                .SelectMany(b => b)
                .ToList();
            var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < words.Count; i++)
            {
                var w = words[i];
                bool Next(params string[] options) => i + 1 < words.Count && options.Any(o => words[i + 1].IsWord(o));
                if (w.IsWord("COMMIT") || w.IsWord("ROLLBACK")) found.Add(w.Text.ToUpperInvariant());
                else if (w.IsWord("BEGIN") && Next("TRAN", "TRANSACTION", "DISTRIBUTED")) found.Add("BEGIN TRAN");
                else if (w.IsWord("SAVE") && Next("TRAN", "TRANSACTION")) found.Add("SAVE TRAN");
                else if ((w.IsWord("ALTER") || w.IsWord("CREATE") || w.IsWord("DROP")) && Next("DATABASE", "FULLTEXT"))
                    found.Add($"{w.Text.ToUpperInvariant()} {words[i + 1].Text.ToUpperInvariant()}");
                else if (w.IsWord("BACKUP") || w.IsWord("RESTORE") || w.IsWord("RECONFIGURE")) found.Add(w.Text.ToUpperInvariant());
            }
            if (found.Count > 0) problems.Add($"{f.RelPath}: {string.Join(", ", found)}");
        }
        return problems;
    }

    /// <summary>CREATE [OR ALTER] / ALTER of a PROC, FUNCTION, TRIGGER or VIEW - which SQL Server requires to be the whole batch.</summary>
    static bool IsModuleBatch(List<SqlText.Token> t)
    {
        int i = 0;
        if (i < t.Count && t[i].IsWord("CREATE"))
        {
            i++;
            if (i + 1 < t.Count && t[i].IsWord("OR") && t[i + 1].IsWord("ALTER")) i += 2;
        }
        else if (i < t.Count && t[i].IsWord("ALTER")) i++;
        else return false;
        return i < t.Count && (t[i].IsWord("PROC") || t[i].IsWord("PROCEDURE") || t[i].IsWord("FUNCTION") || t[i].IsWord("TRIGGER") || t[i].IsWord("VIEW"));
    }

    static SqlConnection AcquireDeployLock(string cs)
    {
        var cn = new SqlConnection(cs);
        cn.Open();
        using var cmd = new SqlCommand("DECLARE @r INT; EXEC @r = sp_getapplock @Resource = N'dbsync-deploy', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;", cn);
        if (Convert.ToInt32(cmd.ExecuteScalar()) < 0)
        {
            cn.Dispose();
            throw new UserException("Another dbsync deploy is running against this database.");
        }
        return cn;
    }

    /// <summary>
    /// Scripts that must re-run because something they depend on is being re-created:
    /// a changed table type drops its dependent modules; CREATE OR ALTER VIEW drops the view's indexes.
    /// </summary>
    static void ExpandDependents(Dictionary<string, RepoFile> repo, HashSet<string> toRun)
    {
        var programmables = repo.Values.Where(r => r.Folder.Area == Area.Programmables).ToList();
        var typeFolder = Layout.Folder(Area.Types).RelPath + "/";
        var types = toRun.Where(p => p.StartsWith(typeFolder, StringComparison.OrdinalIgnoreCase)).Select(ObjectNameFromPath).ToList();
        if (types.Count > 0)
        {
            foreach (var p in programmables)
            {
                var ids = SqlText.IdentifierSet(p.Content);
                if (types.Any(t => ids.Contains(t.Name)) && toRun.Add(p.RelPath))
                    Console.WriteLine($"  (re-running {p.RelPath}: it uses a table type being deployed)");
            }
        }

        foreach (var view in toRun.Where(p => p.StartsWith(Layout.Views + "/", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var (schema, name) = ObjectNameFromPath(view);
            var indexFile = Layout.ObjectFile(Area.Indexes, schema, name);
            if (repo.ContainsKey(indexFile) && toRun.Add(indexFile))
                Console.WriteLine($"  (re-running {indexFile}: its view is being re-created)");
        }
    }

    static (string Schema, string Name) ObjectNameFromPath(string relPath)
    {
        var file = Path.GetFileNameWithoutExtension(relPath);
        var dot = file.IndexOf('.');
        return dot < 0 ? ("", Unescape(file)) : (Unescape(file[..dot]), Unescape(file[(dot + 1)..]));
    }

    static string Unescape(string s) => System.Text.RegularExpressions.Regex.Replace(s, "%([0-9A-F]{2})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());

    /// <summary>Folder order; inside 02_Programmables a dependency order derived from the names each script mentions.</summary>
    static List<RepoFile> Order(Dictionary<string, RepoFile> repo, HashSet<string> toRun)
    {
        var result = new List<RepoFile>();
        var byFolder = toRun.Select(p => repo[p]).GroupBy(r => Layout.FolderIndex(r.RelPath)).OrderBy(g => g.Key);
        foreach (var grp in byFolder)
        {
            var files = grp.OrderBy(r => r.RelPath, StringComparer.OrdinalIgnoreCase).ToList();
            result.AddRange(Layout.Folders[grp.Key].Area == Area.Programmables ? TopoSort(files) : files);
        }
        return result;
    }

    static List<RepoFile> TopoSort(List<RepoFile> files)
    {
        // name → files defining it (bare object name; schema collisions just add harmless edges)
        var byName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            var name = ObjectNameFromPath(files[i].RelPath).Name;
            if (!byName.TryGetValue(name, out var list)) byName[name] = list = [];
            list.Add(i);
        }
        var deps = new List<HashSet<int>>();
        for (int i = 0; i < files.Count; i++)
        {
            var set = new HashSet<int>();
            foreach (var id in SqlText.IdentifierSet(files[i].Content))
                if (byName.TryGetValue(id, out var defs)) foreach (var d in defs) if (d != i) set.Add(d);
            deps.Add(set);
        }

        var done = new bool[files.Count];
        var result = new List<RepoFile>(files.Count);
        while (result.Count < files.Count)
        {
            // files are pre-sorted by path, so subfolder order (functions, views, procedures, triggers) breaks ties
            int pick = -1;
            for (int i = 0; i < files.Count && pick < 0; i++)
                if (!done[i] && deps[i].All(d => done[d])) pick = i;
            if (pick < 0) pick = Array.IndexOf(done, false);   // cycle: fall back to path order
            done[pick] = true;
            result.Add(files[pick]);
        }
        return result;
    }
}
