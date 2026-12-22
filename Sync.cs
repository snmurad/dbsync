namespace DbSync;

public enum Status
{
    InSync,
    /// <summary>Repo and database both unchanged since the last deploy; only the file's formatting differs from dbsync's.</summary>
    FormatOnly,
    ChangedInDb,
    NewInDb,
    DroppedInDb,
    Conflict,
    /// <summary>A conflict with a matching _resolved entry: the repo file is the merged version and will be deployed.</summary>
    Resolved,
    ChangedInRepo,
    NewInRepo,
    RemovedFromRepo,
    /// <summary>Differs, and there is no deploy journal to say which side changed.</summary>
    Differs,
}

public sealed record Item(string Path, Status Status, GenFile? Gen, RepoFile? Repo, JournalEntry? Journal);

/// <summary>Three-way comparison: database (generated now) vs repo file vs deploy journal (last deployed state).</summary>
public static class Analysis
{
    public static bool IsDrift(Status s) => s is Status.ChangedInDb or Status.NewInDb or Status.DroppedInDb or Status.Conflict or Status.Differs;

    public static bool IsManaged(RepoFile r, GenResult gen) => r.Folder.Managed || gen.Files.ContainsKey(r.RelPath);

    public static List<Item> Compare(GenResult gen, Dictionary<string, RepoFile> repo, Dictionary<string, JournalEntry>? journal,
                                     Dictionary<string, Resolution>? resolutions = null)
    {
        var items = new List<Item>();
        var paths = new SortedSet<string>(gen.Files.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var r in repo.Values) if (IsManaged(r, gen)) paths.Add(r.RelPath);

        foreach (var path in paths)
        {
            gen.Files.TryGetValue(path, out var g);
            repo.TryGetValue(path, out var r);
            JournalEntry? j = null;
            journal?.TryGetValue(path, out j);
            Resolution? res = null;
            resolutions?.TryGetValue(path, out res);
            items.Add(new Item(path, Classify(g, r, j, journal is not null, res), g, r, j));
        }
        return items;
    }

    static Status Classify(GenFile? g, RepoFile? r, JournalEntry? j, bool haveJournal, Resolution? res)
    {
        if (g is not null && r is not null)
        {
            if (g.BodyHash == r.BodyHash) return Status.InSync;
            // file never deployed by dbsync, yet object exists and differs
            if (j is null) return haveJournal ? ConflictUnlessResolved(g, r, res) : Status.Differs;
            bool repoChanged = r.FileHash != j.FileHash;
            bool? dbChanged = j.ObjectHash is null ? null : g.BodyHash != j.ObjectHash;
            if (!repoChanged) return dbChanged == false ? Status.FormatOnly : Status.ChangedInDb;
            return dbChanged == false ? Status.ChangedInRepo : ConflictUnlessResolved(g, r, res);
        }
        if (g is not null) return j is not null ? Status.RemovedFromRepo : Status.NewInDb;
        if (j is null) return haveJournal ? Status.NewInRepo : Status.Differs;
        return r!.FileHash == j.FileHash ? Status.DroppedInDb : Status.NewInRepo;
    }

    static Status ConflictUnlessResolved(GenFile g, RepoFile r, Resolution? res) =>
        res?.Accepts(r, g) == true ? Status.Resolved : Status.Conflict;

    static readonly (Status Status, string Code, string Text)[] Labels =
    [
        (Status.ChangedInDb, "M", "changed in the database (not in the repo)"),
        (Status.NewInDb, "A", "new in the database"),
        (Status.DroppedInDb, "D", "dropped in the database"),
        (Status.Conflict, "C", "changed in BOTH the database and the repo"),
        (Status.Differs, "?", "differs - no deploy journal, so dbsync cannot tell which side changed"),
        (Status.Resolved, "R", "pending deploy: resolved conflict - the merged repo version will replace the database version"),
        (Status.ChangedInRepo, "r", "pending deploy: changed in the repo"),
        (Status.NewInRepo, "+", "pending deploy: new in the repo, not in the database"),
        (Status.RemovedFromRepo, "-", "removed from the repo but still in the database (add a DROP script if intended)"),
        (Status.FormatOnly, "f", "formatting only (file will be normalised)"),
    ];

    public static void Print(List<Item> items, int limit = 200)
    {
        foreach (var (status, code, text) in Labels)
        {
            var list = items.Where(i => i.Status == status).ToList();
            if (list.Count == 0) continue;
            Console.WriteLine($"\n{text}: {list.Count}");
            foreach (var i in list.Take(limit)) Console.WriteLine($"  {code} {i.Path}");
            if (list.Count > limit) Console.WriteLine($"  ... and {list.Count - limit} more");
        }
        Console.WriteLine($"\nin sync: {items.Count(i => i.Status == Status.InSync)} of {items.Count}");
    }
}

public static class SyncCommands
{
    static (Catalog Cat, GenResult Gen) ReadDatabase(string cs, DbSyncConfig cfg)
    {
        Console.WriteLine("Reading database catalog...");
        var cat = Catalog.Read(cs, cfg.CommandTimeoutSeconds);
        var gen = Generator.Generate(cat, cfg, cs);
        Console.WriteLine($"Database [{cat.DatabaseName}]: {gen.Files.Count} scriptable files.");
        return (cat, gen);
    }

    static void PrintWarnings(GenResult gen)
    {
        if (gen.Warnings.Count == 0) return;
        Console.WriteLine($"\nWarnings ({gen.Warnings.Count}):");
        foreach (var w in gen.Warnings) Console.WriteLine("  ! " + w);
    }

    /// <summary>Bootstrap: write every object from the database into the folder (database is the source of truth).</summary>
    public static int Extract(string root, string cs, DbSyncConfig cfg, bool force)
    {
        var (_, gen) = ReadDatabase(cs, cfg);
        var repo = RepoFiles.Load(root);
        var managed = repo.Values.Where(r => Analysis.IsManaged(r, gen)).ToList();
        if (managed.Count > 0 && !force)
            throw new UserException($"The folder already holds {managed.Count} object files. Use 'pull' for an incremental sync, or 'extract --force' to regenerate everything from the database.");

        int written = 0, deleted = 0;
        foreach (var g in gen.Files.Values)
        {
            repo.TryGetValue(g.RelPath, out var existing);
            if (RepoFiles.Write(root, g.RelPath, RepoFiles.Compose(g, existing?.Manual, existing?.ManualBefore))) written++;
        }
        foreach (var r in managed.Where(r => !gen.Files.ContainsKey(r.RelPath)))
        {
            RepoFiles.Delete(root, r.RelPath);
            deleted++;
        }
        PrintWarnings(gen);
        Console.WriteLine($"\nExtract complete: {written} files written, {deleted} deleted, {gen.Files.Count - written} unchanged.");
        return 0;
    }

    /// <summary>Downmerge: bring changes made directly in the database into the repo, without touching pending repo changes.</summary>
    public static int Pull(string root, string cs, DbSyncConfig cfg, bool dryRun)
    {
        var (_, gen) = ReadDatabase(cs, cfg);
        var repo = RepoFiles.Load(root);
        var journal = Journal.ReadLatest(cs);
        if (journal is null)
            Console.WriteLine("\n! No deploy journal in this database (never deployed/baselined by dbsync). The database is treated as the source of truth.");

        var resolutions = Resolutions.Load(root);
        var items = Analysis.Compare(gen, repo, journal, resolutions);
        Analysis.Print(items);
        PrintWarnings(gen);

        var conflictDir = Path.Combine(root, Layout.WorkDir, "conflicts");
        if (!dryRun && Directory.Exists(conflictDir)) Directory.Delete(conflictDir, true);

        int written = 0, deleted = 0, conflicts = 0;
        foreach (var i in items)
        {
            bool takeDb = i.Status is Status.ChangedInDb or Status.NewInDb or Status.Differs or Status.FormatOnly;
            if (takeDb && i.Repo is { MissingMarkers: true } && i.Gen is not null)
            {
                Console.WriteLine($"  ! {i.Path} has no <dbsync:generated> markers - database version written to {Layout.WorkDir}/conflicts instead");
                if (!dryRun) WriteConflict(root, i);
                conflicts++;
                continue;
            }
            if (takeDb && i.Gen is not null)
            {
                var composed = RepoFiles.Compose(i.Gen, i.Repo?.Manual, i.Repo?.ManualBefore);
                if (!dryRun && RepoFiles.Write(root, i.Path, composed))
                {
                    written++;
                    // Formatting-only rewrite of a resolved file: same deployed content, new file hash. Carry the
                    // resolution over so environments that haven't deployed it yet (Live) still accept it.
                    if (i.Status == Status.FormatOnly && i.Repo is not null
                        && resolutions.TryGetValue(i.Path, out var res) && res.MatchesFile(i.Repo))
                    {
                        res.FileHash = SqlText.Hash(composed);
                        Resolutions.Save(root, i.Path, res);
                        Console.WriteLine($"  {Resolutions.FileFor(i.Path)} updated for the reformatted file");
                    }
                }
                else if (dryRun) written++;
            }
            else if (i.Status == Status.DroppedInDb || (i.Status == Status.Differs && i.Gen is null))
            {
                if (i.Status == Status.Differs) continue; // never delete files without a journal to prove they were deployed
                if (!dryRun) RepoFiles.Delete(root, i.Path);
                deleted++;
            }
            else if (i.Status == Status.Conflict && i.Gen is not null)
            {
                if (!dryRun) WriteConflict(root, i);
                conflicts++;
            }
        }

        // resolutions whose script was edited (or removed) since 'resolve' can never match again
        var dead = Resolutions.Dead(resolutions, RepoFiles.Load(root));
        if (dead.Count > 0)
        {
            Console.WriteLine($"\n{(dryRun ? "Would remove" : "Removed")} {dead.Count} resolution file(s) that no longer apply (the script changed since it was resolved):");
            foreach (var path in dead)
            {
                Console.WriteLine($"  {Resolutions.FileFor(path)}");
                if (!dryRun) Resolutions.Delete(root, path);
            }
        }

        Console.WriteLine($"\n{(dryRun ? "Dry run - would write" : "Pull complete: wrote")} {written} files, {(dryRun ? "would delete" : "deleted")} {deleted}.");
        if (conflicts > 0)
        {
            Console.WriteLine($"{conflicts} conflict(s): the repo files were left as they are and the database versions were written to " +
                              $"{Path.Combine(root, Layout.WorkDir, "conflicts")}.");
            Console.WriteLine("For each one: merge the database version into the repo file, run 'dbsync resolve <script>', " +
                              $"and commit the script together with its {Resolutions.Folder}/ file. " +
                              "(If the database version already is the merged one, copy it over the repo file instead - no resolve needed.)");
            return 2;
        }
        return 0;
    }

    static void WriteConflict(string root, Item i)
    {
        var dir = Path.Combine(root, Layout.WorkDir);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "*\n");
        RepoFiles.Write(dir, "conflicts/" + i.Path, RepoFiles.Compose(i.Gen!, i.Repo?.Manual, i.Repo?.ManualBefore));
    }

    /// <summary>Report drift; exit code 1 when the database has changes the repo does not.</summary>
    public static int Check(string root, string cs, DbSyncConfig cfg)
    {
        var (_, gen) = ReadDatabase(cs, cfg);
        var journal = Journal.ReadLatest(cs);
        if (journal is null) Console.WriteLine("\n! No deploy journal in this database - run 'baseline' once the folder matches it.");
        var items = Analysis.Compare(gen, RepoFiles.Load(root), journal, Resolutions.Load(root));
        Analysis.Print(items);
        PrintWarnings(gen);
        var drift = items.Count(i => Analysis.IsDrift(i.Status));
        Console.WriteLine(drift == 0 ? "\nNo database drift." : $"\nDRIFT: {drift} file(s) differ because of changes made in the database. Run 'dbsync pull'" +
            (items.Any(i => i.Status == Status.Conflict) ? "; for conflicts, merge and then run 'dbsync resolve <script>'." : "."));
        return drift == 0 ? 0 : 1;
    }

    /// <summary>
    /// Record that the developer merged the current database version into the repo file, so the conflict
    /// becomes a pending repo change that deploy may apply. Reads the database only - works with a read-only login.
    /// </summary>
    public static int Resolve(string root, string cs, DbSyncConfig cfg, IReadOnlyList<string> targets, bool dryRun)
    {
        if (targets.Count == 0)
            throw new UserException("Name the script(s) to resolve, e.g. 'dbsync resolve dbo.GetCases' or a path under the folder. Wildcards (*) are allowed.");

        var (cat, gen) = ReadDatabase(cs, cfg);
        var journal = Journal.ReadLatest(cs)
            ?? throw new UserException("This database has no deploy journal, so there is nothing to resolve against. Run 'baseline' first.");
        var repo = RepoFiles.Load(root);
        var resolutions = Resolutions.Load(root);
        var items = Analysis.Compare(gen, repo, journal, resolutions);

        var chosen = new List<Item>();
        var problems = new List<string>();
        foreach (var target in targets)
        {
            var matches = items.Where(i => Matches(root, i.Path, target)).ToList();
            if (matches.Count == 0) { problems.Add($"'{target}' matches no script in the folder or the database."); continue; }
            var conflicts = matches.Where(i => i.Status is Status.Conflict or Status.Resolved).ToList();
            if (conflicts.Count == 0)
            {
                foreach (var m in matches) problems.Add($"{m.Path} is not in conflict ({Describe(m.Status)}) - nothing to resolve.");
                continue;
            }
            chosen.AddRange(conflicts.Where(c => !chosen.Contains(c)));
        }
        if (problems.Count > 0)
        {
            problems.ForEach(p => Console.WriteLine("ERROR: " + p));
            return 4;
        }

        int recorded = 0;
        foreach (var i in chosen.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (i.Status == Status.Resolved)
            {
                Console.WriteLine($"  = {i.Path} is already resolved for this database version");
                continue;
            }
            resolutions.TryGetValue(i.Path, out var res);
            if (res is null || !res.MatchesFile(i.Repo!))
                res = new Resolution { FileHash = i.Repo!.FileHash };   // an entry for an older file version is dead: replace it
            res.ServerVersions.Add(new ResolvedServerVersion { Hash = i.Gen!.BodyHash, Database = cat.DatabaseName, ResolvedOn = DateTime.UtcNow });
            Console.WriteLine($"  R {i.Path}  ->  {Resolutions.FileFor(i.Path)}");
            if (!dryRun)
            {
                Resolutions.Save(root, i.Path, res);
                RepoFiles.Delete(Path.Combine(root, Layout.WorkDir), "conflicts/" + i.Path);
            }
            recorded++;
        }

        if (dryRun) Console.WriteLine($"\nDry run - would record {recorded} resolution(s).");
        else if (recorded > 0)
        {
            Console.WriteLine($"\nResolved {recorded} conflict(s). Commit each script together with its {Resolutions.Folder}/ file - the deploy reads them from the repo.");
            Console.WriteLine("If you edit a script again, run 'dbsync resolve' on it again: a resolution only covers the exact file you resolved.");
        }
        return 0;
    }

    static string Describe(Status s) => s switch
    {
        Status.InSync => "in sync",
        Status.FormatOnly => "formatting only",
        Status.ChangedInDb => "changed only in the database - run 'pull'",
        Status.NewInDb => "new in the database - run 'pull'",
        Status.DroppedInDb => "dropped in the database - run 'pull'",
        Status.ChangedInRepo => "pending deploy: changed only in the repo",
        Status.NewInRepo => "pending deploy: new in the repo",
        Status.RemovedFromRepo => "removed from the repo",
        Status.Differs => "no deploy journal - run 'baseline'",
        _ => s.ToString(),
    };

    /// <summary>A target is a path (relative to the folder or the current directory) or a schema.name, optionally with * wildcards.</summary>
    static bool Matches(string root, string relPath, string target)
    {
        var t = target.Replace('\\', '/');
        if (t.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        {
            var full = Path.GetFullPath(target);
            var fromCwd = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? Path.GetRelativePath(root, full).Replace('\\', '/') : null;
            return SqlText.WildcardMatch(relPath, t) || (fromCwd is not null && SqlText.WildcardMatch(relPath, fromCwd));
        }
        return SqlText.WildcardMatch(Path.GetFileNameWithoutExtension(relPath), t);
    }

    /// <summary>Adopt an existing database: record every script as deployed without running it.</summary>
    public static int Baseline(string root, string cs, DbSyncConfig cfg, bool force)
    {
        var (_, gen) = ReadDatabase(cs, cfg);
        var repo = RepoFiles.Load(root);
        var journal = Journal.ReadLatest(cs);
        if (journal is { Count: > 0 } && !force)
            throw new UserException($"The database already has {journal.Count} journal entries. Use --force to baseline again.");

        var items = Analysis.Compare(gen, repo, null);
        var differing = items.Where(i => i.Status != Status.InSync).ToList();
        if (differing.Count > 0)
        {
            Analysis.Print(differing);
            if (!force) throw new UserException($"{differing.Count} file(s) do not match the database. Run 'pull' (or 'extract') first, or use --force to baseline anyway.");
        }

        Journal.Ensure(cs);
        using var cn = new Microsoft.Data.SqlClient.SqlConnection(cs);
        cn.Open();
        using var tx = cn.BeginTransaction();
        foreach (var r in repo.Values.OrderBy(r => r.RelPath, StringComparer.OrdinalIgnoreCase))
        {
            gen.Files.TryGetValue(r.RelPath, out var g);
            Journal.Insert(cn, tx, r.RelPath, r.FileHash, Analysis.IsManaged(r, gen) ? g?.BodyHash : null, "baselined");
        }
        tx.Commit();
        Console.WriteLine($"\nBaseline recorded for {repo.Count} scripts. Future deploys only run scripts that change.");
        return 0;
    }
}
