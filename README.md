# dbsync
dbsync keeps the database/objects in a folder inside your repository and a SQL Server database in sync, in both directions. It pulls changes made directly on a server into the repo, and deploys new or changed scripts from the repo to a server in one all-or-nothing transaction. It reduces object comparisons by hand.

___

# dbsync

dbsync keeps the SQL scripts in `Database/TenantDatabase` and a SQL Server tenant database in step with each other. It works in both directions:

- **pull** takes changes someone made directly in the database and writes them into the repo.
- **deploy** takes new and changed scripts from the repo and runs them against the database.

By `TenantDatabase` I mean, your database. The one where you want the deployments. It uses DbUp to run the scripts. And you can integrate it in the pipelines as well. To automate your process.

It's a .NET 10 console app, and it uses DbUp to run the scripts. This page covers how to use it. For how to write the SQL itself (renaming columns, changing types, data fixes)

## Contents

- [Quick start](#quick-start)
- [How it works](#how-it-works)
- [Connecting to a database](#connecting-to-a-database)
- [Commands](#commands): [extract](#extract), [baseline](#baseline), [check](#check), [pull](#pull), [resolve](#resolve), [deploy](#deploy)
- [Exit codes](#exit-codes)
- [dbsync.json](#dbsyncjson)
- [The TenantDatabase folder](#the-tenantdatabase-folder)
- [The deploy journal](#the-deploy-journal)
- [Everyday tasks](#everyday-tasks)
- [Troubleshooting](#troubleshooting)

## Quick start

You need the .NET 10 SDK to build it. From the repo root:

```powershell
dotnet publish Database\Tools\DbSync -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o C:\Tools\dbsync
```

This gives you a single `dbsync.exe` with .NET built in, so it also runs on machines that don't have .NET installed. Add `C:\Tools\dbsync` to your `PATH`, or call it by its full path.

Then point it at a database and see how the two compare. `check` only reads, so it's a safe first command:

```powershell
$env:DBSYNC_CONNECTION = "Server=MYSERVER;Database=MyTenantDb;Integrated Security=true;TrustServerCertificate=true"
dbsync check --path Database\TenantDatabase
```

If you'd rather not publish it, run it from source. Everything after `--` goes to dbsync:

```powershell
dotnet run --project Database\Tools\DbSync -- check --path Database\TenantDatabase
```

`dbsync --help` lists every command and option, and `dbsync --version` prints the version.

## How it works

To work out what changed, dbsync compares three things for every object:

1. **The database** as it is right now.
2. **The file** in the repo.
3. **The deploy journal**, a table in the database that records what was last deployed.

The journal is what lets it tell *who* changed something. If the file and the database differ, that alone doesn't say which one moved. Comparing each of them with the last deploy does:

| Database since last deploy | File since last deploy | What it means |
|---|---|---|
| Changed | Same | Drift. `pull` brings it into the repo. |
| Same | Changed | Your pending work. `deploy` will run it. |
| Changed | Changed | A conflict. You merge it, then run `resolve`. |

**Drift** means the database has a change that the repo doesn't know about. Pending work in the repo is not drift.

## Connecting to a database

There are two ways to pass the connection string. If you use both, `--connection` wins.

- `--connection "<connection string>"`
- the `DBSYNC_CONNECTION` environment variable

Use the environment variable when the string contains a password, so the password isn't on the command line. dbsync prints the server and database name when it starts, but never the credentials.

With Windows authentication:

```text
Server=MYSERVER;Database=MyTenantDb;Integrated Security=true;TrustServerCertificate=true
```

With a SQL login:

```text
Server=MYSERVER;Database=MyTenantDb;User ID=<login>;Password=<password>;TrustServerCertificate=true
```

dbsync works on one database at a time. For several tenants, run it once per database.

**Permissions**

| Commands | What the login needs in the database |
|---|---|
| `extract`, `pull`, `check`, `resolve`, and `deploy --dry-run` | `db_datareader` and `VIEW DEFINITION` |
| `deploy`, `baseline` | `db_ddladmin`, `db_datareader`, `db_datawriter`, `EXECUTE` and `VIEW DEFINITION` |

Don't skip `VIEW DEFINITION`. Without it, SQL Server hides objects from the login, and dbsync could take them for dropped objects.

## Commands

```text
dbsync <command> [options]
```

| Command | What it does | Writes to |
|---|---|---|
| [`extract`](#extract) | Fills an empty folder with every object in the database | Repo |
| [`baseline`](#baseline) | Marks every script as already deployed, without running any | Database (journal only) |
| [`check`](#check) | Reports the differences | Nothing |
| [`pull`](#pull) | Brings database changes into the repo | Repo |
| [`resolve`](#resolve) | Records that you've merged a conflict | Repo |
| [`deploy`](#deploy) | Runs new and changed scripts | Database |

These two options work with every command:

| Option | Meaning |
|---|---|
| `--path <folder>` | The `TenantDatabase` folder, which must contain `dbsync.json`. Defaults to the current directory. |
| `--connection <string>` | The connection string. Defaults to `DBSYNC_CONNECTION`. |

The examples below leave out both, assuming you're in `Database\TenantDatabase` with `DBSYNC_CONNECTION` set.

### extract

Reads every object from the database and writes one script per object. You use it once, to fill the folder for the first time.

```powershell
dbsync extract
```

| Option | Meaning |
|---|---|
| `--force` | Run even though the folder already has object files. |

Be careful with `--force`. It rewrites the files from the database and deletes the files of objects the database doesn't have, including work you haven't deployed yet. It does keep your manual sections in the files it rewrites. For normal updates, use `pull`.

### baseline

Tells dbsync "this database already matches these files". It records every script in the journal without running any of them. Do this once for each existing database, so that the first deploy doesn't try to run everything.

```powershell
dbsync baseline
```

| Option | Meaning |
|---|---|
| `--force` | Baseline even if some files don't match the database, or if the journal already has entries. |

Without `--force`, it stops if anything differs and lists the differences. Fix those first where you can. If you force it, dbsync treats the mismatched files as deployed, so they won't run until they change again.

It also records everything in `05_data_fixations` as already run. If a fix still has to run on this database, add it after the baseline.

### check

Compares the database with the folder and prints what differs. It never changes anything.

```powershell
dbsync check
```

It exits with 1 if there is drift, and 0 if there isn't, which makes it a good pull request check. Pending repo changes don't count as drift, so they don't fail it.

Each file in the report has a code:

| Code | Meaning | Drift? |
|---|---|---|
| `M` | Changed in the database | Yes |
| `A` | New in the database | Yes |
| `D` | Dropped from the database | Yes |
| `C` | Conflict: changed in both the database and the repo | Yes |
| `?` | Differs, but the database has no journal, so dbsync can't say who changed it | Yes |
| `R` | Conflict you've already resolved, waiting to be deployed | No |
| `r` | Changed in the repo, waiting to be deployed | No |
| `+` | New in the repo, waiting to be deployed | No |
| `-` | File removed from the repo, but the object is still in the database | No |
| `f` | Only the formatting differs. The next `pull` tidies the file. | No |

`pull` prints the same report before it writes anything.

### pull

Brings changes made directly in the database into your folder.

```powershell
dbsync pull --dry-run   # look first
dbsync pull             # then do it
```

| Option | Meaning |
|---|---|
| `--dry-run` | Show what would change without writing any files. |

What it does with each object:

| Situation | Result |
|---|---|
| Changed or new in the database | Writes the file. Manual sections are kept. |
| Dropped from the database | Deletes the file. |
| Changed only in the repo | Leaves your file alone. |
| Changed in both | Leaves your file alone, writes the database version to `.dbsync/conflicts/`, and exits with 2. |

Always go through the result with `git diff` before you commit. Pull takes everything it finds, including someone's leftover debug code.

> **If the database has no journal**, pull can't tell your changes from the database's, so it treats the database as correct and overwrites files that differ. Commit your work before you pull from a database that was never baselined.

### resolve

When an object has changed in both places, you merge the two versions yourself. `resolve` then tells dbsync that you've done it. Without this step the conflict keeps coming back, because dbsync can't tell a merged file from one nobody looked at.

1. Run `dbsync pull`. The database version lands in `.dbsync/conflicts/`, under the same path as the script.
2. Merge it into the real file in the repo.
3. Record the merge:
   ```powershell
   dbsync resolve dbo.GetReportDetail
   ```
4. Commit the script **and** the new file under `_resolved/` together. The deploy needs both.

You can name scripts in several ways, and pass more than one at a time:

```powershell
dbsync resolve dbo.GetReportDetail
dbsync resolve 02_Programmables/03_StoredProcedures/dbo.GetReportDetail.sql
dbsync resolve dbo.GetReport* dbo.SaveReport
```

| Option | Meaning |
|---|---|
| `--dry-run` | Show what would be recorded without writing it. |

A few things to know:

- A resolution covers one exact version of your file and one exact version of the database object. If either changes afterwards, merge again if needed and run `resolve` again. So finish editing first and resolve last.
- If you want to throw away the database change, keep your file as it is and run `resolve`. The deploy will overwrite the database version. Tables are the exception: a column someone added on the server stays there until a script drops it.
- If the database version is already what you want, copy the conflict file over your file. They now match, so there is nothing to resolve.
- Don't edit the files in `_resolved/` by hand.

### deploy

Runs the scripts that are new or have changed since the last deploy to this database.

```powershell
dbsync deploy --dry-run   # see the list and the order
dbsync deploy
```

What happens, in order:

1. It picks the scripts to run by comparing each file with the journal.
2. It checks those objects for drift. If one was changed directly in the database, it stops with exit code 3 and runs nothing.
3. It puts the scripts in order: folder by folder, with functions, views, procedures and triggers sorted so that the ones others depend on come first.
4. It runs everything in **one transaction**. If any script fails, the whole deploy rolls back and exits with 5.
5. It updates the journal.

The database has to exist already, because dbsync doesn't create it. Only one deploy can run against a database at a time; a second one stops with an error.

| Option | Meaning |
|---|---|
| `--dry-run` | List what would run, and do the drift and script checks, without running anything. |
| `--skip-drift-check` | Deploy even if objects were changed in the database. **This overwrites those changes.** |
| `--rerun-all` | Run every re-runnable script, changed or not. Scripts in `05_data_fixations` still run only once. |
| `--accept-changed-once` | If a data fix was edited after it ran, record the new version without running it. Otherwise this stops the deploy. |
| `--transaction-per-script` | Commit after each script instead of all at the end. If one fails, the scripts before it stay applied and the next deploy carries on from there. |

Because the deploy already runs in a transaction, scripts can't have their own. It refuses scripts containing `BEGIN TRAN`, `COMMIT`, `ROLLBACK` or `SAVE TRAN`, and statements that can't run in a transaction, such as `ALTER DATABASE` or `BACKUP`. Transactions *inside* a procedure, function or trigger are fine.

Locks are held until the final commit, so run big deploys at a quiet time.

## Exit codes

| Code | Meaning | Comes from |
|---|---|---|
| 0 | OK | All commands |
| 1 | Drift found | `check` |
| 2 | Conflicts to merge | `pull` |
| 3 | Blocked by drift, nothing was run | `deploy` |
| 4 | Wrong usage, configuration, connection or script problem | All commands |
| 5 | A script failed | `deploy` |

With exit code 5 everything is rolled back, unless you used `--transaction-per-script`.

## dbsync.json

This is the configuration file. It sits in the root of `TenantDatabase`, and dbsync won't run without it. The same settings apply to every database you use the folder with.

Here's an example with everything filled in:

```json
{
  // Objects dbsync should ignore
  "exclude": [
    "dbo.*_temp",
    "dbo.zz_*",
    "_database.MyDatabaseTrigger"
  ],

  // Tables whose rows should be scripted too
  "referenceData": [
    {
      "table": "dbo.DropdownValues",
      "mode": "upsert",
      "keyColumns": ["CategoryType", "DropdownValue"],
      "ignoreColumns": ["CreatedOn"],
      "maxRows": 10000
    }
  ],

  // Query and script timeout, in seconds
  "commandTimeoutSeconds": 600
}
```

The names and values are only examples, so check them against your own tables. `//` comments and trailing commas are allowed. Setting names are case-sensitive, and a misspelled one is ignored without a warning, so check the spelling if a setting seems to have no effect.

### Top-level settings

| Setting | Type | Default | Meaning |
|---|---|---|---|
| `exclude` | list of strings | empty | Objects that dbsync doesn't read from the database |
| `referenceData` | list of objects | empty | Tables whose rows are scripted, not just their structure |
| `commandTimeoutSeconds` | number | `600` | How long a single query or script batch may run |

### exclude

Each entry is a pattern matched against `schema.name`. Upper and lower case are treated the same. `*` matches any number of characters and `?` matches exactly one.

| Pattern | Leaves out |
|---|---|
| `dbo.OldReport` | That one object |
| `dbo.*_temp` | Everything in `dbo` ending in `_temp` |
| `staging.*` | The whole `staging` schema |
| `_database.DDLAudit` | The database-level trigger `DDLAudit` (these use `_database` as their schema) |

Some things are always left out: dbsync's own `dbsync` schema, DbUp's `SchemaVersions` table and the SQL Server diagram objects.

If you exclude an object that already has a script in the folder, delete the script in the same change. Otherwise dbsync sees a file with no matching object and reports it as dropped (`D`).

### referenceData

Normally dbsync scripts the structure of a table but not its rows. List a table here and its rows are scripted as well, into `03_Dml/<schema>.<table>.sql`. This suits small lookup tables that should be the same everywhere.

| Setting | Required | Default | Meaning |
|---|---|---|---|
| `table` | Yes | | Table name as `schema.table`. Without a schema, `dbo` is assumed. |
| `mode` | No | `insert-missing` | `insert-missing` adds rows that aren't there yet and leaves existing ones alone. `upsert` also updates rows that differ. |
| `keyColumns` | No | The primary key | The columns that identify a row. Required if the table has no primary key. |
| `ignoreColumns` | No | None | Columns to leave out of the script, for example values that each tenant sets for itself. |
| `maxRows` | No | `5000` | Safety limit. The table must have fewer rows than this, or it's skipped with a warning. |

Good to know:

- Rows are **never deleted**, in either mode. To remove one, write a script in `05_data_fixations`.
- Changes to these rows in the database show up as drift, just like a changed procedure.
- An ignored column isn't filled in when a row is inserted, so it must allow `NULL` or have a default.
- Key columns can't be ignored.
- Computed columns are left out automatically. Columns of type `rowversion`, `sql_variant`, `geography`, `geometry` or `hierarchyid` aren't supported, so add them to `ignoreColumns`.

After you add a table, run `dbsync pull` to create its script.

## The TenantDatabase folder

Scripts run in this folder order:

| Folder | Contents | Runs |
|---|---|---|
| `01_ddl/01_Schemas` | Schemas | When changed |
| `01_ddl/02_Types` | Alias types and table types | When changed |
| `01_ddl/03_Sequences` | Sequences | When changed |
| `01_ddl/04_Tables` | Tables, one file each | When changed |
| `01_ddl/05_Synonyms` | Synonyms | When changed |
| `02_Programmables` | Functions, views, stored procedures and triggers | When changed |
| `03_Dml` | Reference data, plus your own re-runnable data scripts | When changed |
| `04_design` | Keys, indexes, foreign keys and check constraints, one file per table for each | When changed |
| `05_data_fixations` | One-time data fixes | Once per database |

And these are not deployed:

| Item | What it is | Commit it? |
|---|---|---|
| `dbsync.json` | The configuration | Yes |
| `_resolved/` | Merged conflicts, written by `resolve` | Yes |
| `.dbsync/` | Scratch space for conflict copies | No, it's git-ignored |

Object files are named `schema.Name.sql`, for example `dbo.GetReportDetail.sql`. A `.sql` file outside the folders above is ignored, and `deploy` prints a warning about it.

**Sections in a file.** Table and `04_design` files have three sections, marked with comments. They run from top to bottom:

```sql
-- <dbsync:manual-before>
-- Yours. Runs first. For renames.
-- </dbsync:manual-before>

-- <dbsync:generated>
-- dbsync's. Rewritten by pull.
-- </dbsync:generated>

-- <dbsync:manual>
-- Yours. Runs last. For type changes, dropped columns and backfills.
-- </dbsync:manual>
```

Don't change the marker lines. The whole file runs again whenever any part of it changes, so whatever you put in the manual sections has to be safe to run more than once.

**What it doesn't script:** users and permissions, encrypted modules, CLR objects, the versioning of temporal tables and memory-optimised table settings. dbsync warns you about these when it finds them, except for users and permissions.

## The deploy journal

dbsync keeps its history in the table `dbsync.DeployJournal`, inside each database. `baseline` or the first `deploy` creates it. A row is added each time a script is run or recorded, and the newest row for a script is the one that counts.

| Column | Meaning |
|---|---|
| `Id` | Row number |
| `ScriptPath` | Path of the script inside `TenantDatabase` |
| `FileHash` | Fingerprint of the whole file as it was deployed. Shows whether the file has changed since. |
| `ObjectHash` | Fingerprint of the object in the database after the deploy. Shows whether the database has changed since. `NULL` for scripts that don't belong to one object, such as data fixes. |
| `Action` | `executed` (it ran), `baselined` (recorded by `baseline`) or `accepted` (recorded by `--accept-changed-once`) |
| `AppliedOn` | When, in UTC |
| `AppliedBy` | The login that did it |
| `ToolVersion` | The dbsync version used |

To see the latest activity:

```sql
SELECT TOP (20) * FROM dbsync.DeployJournal ORDER BY Id DESC;
```

Don't edit this table by hand. dbsync relies on it to know what's safe to overwrite. Changes to line endings, trailing spaces or the byte order mark don't affect the fingerprints, so they don't trigger a deploy.

## Everyday tasks

**Set up the folder and an existing database for the first time**

```powershell
dbsync extract    # fill the folder, then review and commit
dbsync baseline   # mark this database as up to date
```

For each further database, run `check` first, sort out the differences, then run `baseline`.

**Bring server changes into the repo before a release**

```powershell
dbsync pull --dry-run
dbsync pull
git diff
```

**Release**

```powershell
dbsync deploy --dry-run
dbsync deploy
dbsync check
```

**Get a table change scripted for you.** Make the change in your own dev database, run `dbsync pull` against it on your branch, and keep only the files you meant to change. Renames, type changes and dropped columns still need a hand-written part.

**Drop an object.** Deleting its file isn't enough, because dbsync never drops an object just because its file is gone. Delete the file and add a script to `05_data_fixations`:

```sql
DROP PROCEDURE IF EXISTS [dbo].[OldReport];
```

## Troubleshooting

| What you see | Why, and what to do |
|---|---|
| `dbsync.json not found` | `--path` isn't pointing at the `TenantDatabase` folder. |
| A long .NET error mentioning `System.Text.Json` | `dbsync.json` isn't valid JSON. Look for a missing quote, bracket or comma. |
| `No connection string` | Pass `--connection` or set `DBSYNC_CONNECTION`. In a new terminal you need to set it again. |
| `DEPLOY BLOCKED` (exit code 3) | Someone changed the object in the database. Run `pull`, merge if there's a conflict, `resolve`, commit, and deploy again. |
| The same conflict keeps coming back | You merged the file but didn't run `resolve`, or you edited the file afterwards. Run `resolve` again. |
| It works locally, but the pipeline says `was it committed?` | The file under `_resolved/` is missing from the commit. |
| `already ran on ... and has since been edited` | A data fix was changed after it ran. Undo the edit and add a new script instead. |
| `cannot run inside the single deploy transaction` | The script has its own transaction or a statement like `ALTER DATABASE`. Take it out. |
| `Another dbsync deploy is running` | Wait for the other deploy to finish, then try again. |
| `Nothing to deploy`, but you expected something | The journal already has this version of the file. Check that you're on the right branch and database, then look at the script's rows in `dbsync.DeployJournal`. |
| Exit code `-2147450730` | The exe can't find .NET on that machine. Publish it with `--self-contained`. |
| Permission error on something the script doesn't mention | Look for a database trigger. An audit trigger that fires on `CREATE` or `ALTER` runs as the deploy login, so that login needs the permissions the trigger uses. |
