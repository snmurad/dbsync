# End-to-end test against LocalDB. From Database/Tools/DbSync:  dotnet build; powershell -File tests\e2e.ps1
# Creates (and drops/re-creates) DbSyncTest_Source, DbSyncTest_Target and DbSyncTest_Fresh on (localdb)\MSSQLLocalDB.
$ErrorActionPreference = 'Continue'
$here = $PSScriptRoot
$s = Join-Path $env:TEMP 'dbsync-e2e'
New-Item -ItemType Directory -Force $s | Out-Null
$tool = (Resolve-Path "$here\..").Path
$t = "$s\TenantDatabase"
$srv = '(localdb)\MSSQLLocalDB'
$csSource = "Server=$srv;Database=DbSyncTest_Source;Integrated Security=true;TrustServerCertificate=true"
$csTarget = "Server=$srv;Database=DbSyncTest_Target;Integrated Security=true;TrustServerCertificate=true"
$csFresh = "Server=$srv;Database=DbSyncTest_Fresh;Integrated Security=true;TrustServerCertificate=true"
$dll = "$tool\bin\Debug\net10.0\dbsync.dll"
$version = ([regex]::Match((Get-Content "$tool\DbSync.csproj" -Raw), '<Version>([^<]+)</Version>')).Groups[1].Value
$results = @()
$folder = $t   # the folder Run passes as --path (the fresh-database tests switch it to a copy)

function Record($name, $expected, $code, $out) {
    $script:results += [pscustomobject]@{ Step = $name; Expected = $expected; Actual = $code; Ok = ($code -eq $expected) }
    if ($code -ne $expected) { Write-Host "---- $name (exit $code, expected $expected)"; Write-Host $out }
}
function Run($name, $expected, [string[]]$dbsyncArgs, $cs) {
    $env:DBSYNC_CONNECTION = $cs
    $out = & dotnet $dll @dbsyncArgs --path $script:folder 2>&1 | Out-String
    Record $name $expected $LASTEXITCODE $out
    return $out
}
# no --path added: for testing the command line itself
function RunRaw($name, $expected, [string[]]$dbsyncArgs, $cs) {
    $env:DBSYNC_CONNECTION = $cs
    $out = & dotnet $dll @dbsyncArgs 2>&1 | Out-String
    Record $name $expected $LASTEXITCODE $out
    return $out
}
function Sql($db, $query) { sqlcmd -S $srv -E -d $db -I -b -W -h -1 -Q "SET NOCOUNT ON; $query" }
function Assert($name, $cond) { $script:results += [pscustomobject]@{ Step = $name; Expected = 'True'; Actual = "$cond"; Ok = [bool]$cond } }

# fresh databases and folder
sqlcmd -S $srv -E -b -I -f 65001 -i "$here\seed.sql" | Out-Null
if (Test-Path $t) { Remove-Item -Recurse -Force $t }
Copy-Item -Recurse (Resolve-Path "$here\..\..\..\TenantDatabase").Path $t
(Get-Content "$t\dbsync.json" -Raw).Replace('"exclude": [', '"exclude": [ "dbo.*_temp"').Replace('"referenceData": [', '"referenceData": [ { "table": "dbo.DropdownValues", "mode": "upsert", "ignoreColumns": ["CreatedOn"] }') | Set-Content "$t\dbsync.json" -Encoding utf8

# ---- command line
RunRaw 'cli: no arguments prints usage' 4 @() $csSource | Out-Null
$o = RunRaw 'cli: --help' 0 @('--help') $csSource
Assert 'cli: help lists resolve' ($o -match 'resolve <script>')
$o = RunRaw 'cli: --version' 0 @('--version') $csSource
Assert "cli: version is $version (csproj)" ($o.Trim() -eq $version)
Run 'cli: unknown command' 4 @('frobnicate') $csSource | Out-Null
Run 'cli: unknown option' 4 @('check', '--nope') $csSource | Out-Null
Run 'cli: stray argument on check' 4 @('check', 'extra') $csSource | Out-Null
Run 'cli: --connection needs a value' 4 @('check', '--connection') $csSource | Out-Null
$o = Run 'cli: no connection string' 4 @('check') $null
Assert 'cli: says how to pass a connection' ($o -match 'DBSYNC_CONNECTION')
$o = RunRaw 'cli: folder without dbsync.json' 4 @('check', '--path', $s) $csSource
Assert 'cli: names dbsync.json' ($o -match 'dbsync.json not found')
$o = Run 'cli: credentials are never printed (empty folder: all drift)' 1 @('check') "$csSource;Password=NotARealSecret42"
Assert 'cli: password absent, server and database shown' (($o -notmatch 'NotARealSecret42') -and ($o -match 'database DbSyncTest_Source'))

$o = Run 'extract source' 0 @('extract') $csSource
Assert 'extract has no signature warnings' (-not ($o -match 'signature read from'))
Run 'extract again refuses' 4 @('extract') $csSource | Out-Null
Run 'deploy to empty target' 0 @('deploy') $csTarget | Out-Null
$o = Run 'second deploy is a no-op' 0 @('deploy') $csTarget
Assert 'second deploy ran nothing' ($o -match 'Nothing to deploy')
Run 'rerun-all (idempotency)' 0 @('deploy', '--rerun-all') $csTarget | Out-Null
Run 'check target in sync' 0 @('check') $csTarget | Out-Null
Run 'check source in sync (no journal)' 0 @('check') $csSource | Out-Null
Assert 'no duplicate FKs after rerun' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.foreign_keys") -eq '2')
Assert 'reference rows intact' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM dbo.DropdownValues") -eq '3')
RunRaw 'cli: --path=value syntax' 0 @('check', "--path=$t") $csTarget | Out-Null
Assert 'extract skipped excluded object (dbo.*_temp)' (-not (Test-Path "$t\02_Programmables\03_StoredProcedures\dbo.Cleanup_temp.sql"))
Assert 'disabled trigger stays disabled' ((Sql DbSyncTest_Target "SELECT is_disabled FROM sys.triggers WHERE name = 'trg_Case_Audit'") -eq '1')
Assert 'database trigger deployed' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.triggers WHERE parent_class = 0 AND name = 'DDLAudit'") -eq '1')
Assert 'indexed view index deployed' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.indexes WHERE name = 'IXV_CustomerCount'") -eq '1')
Assert 'Urdu reference text intact' ((Sql DbSyncTest_Target "SELECT CASE WHEN Label = NCHAR(1575) + NCHAR(1585) + NCHAR(1583) + NCHAR(1608) THEN 1 ELSE 0 END FROM dbo.DropdownValues WHERE Id = 3") -eq '1')
Assert "journal records tool version $version" ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM dbsync.DeployJournal WHERE ToolVersion <> '$version' OR AppliedBy = ''") -eq '0')

# ---- drift on the server + pending repo changes
@"
CREATE OR ALTER PROCEDURE [dbo].[GetCases] @ids dbo.IdList READONLY AS
BEGIN
    -- hotfix made directly on the server
    SELECT v.CaseID FROM dbo.vwOpenCases v JOIN @ids i ON i.Id = v.CaseID;
END
GO
ALTER TABLE dbo.Customer ADD Email nvarchar(320) NULL;
GO
CREATE PROCEDURE dbo.HotfixReport AS SELECT COUNT(*) AS n FROM dbo.Customer;
GO
DROP PROCEDURE dbo.NewName;
GO
CREATE OR ALTER PROCEDURE dbo.LegacyQuoted AS SELECT 'changed on the server' AS s;
GO
"@ | Set-Content "$s\drift.sql" -Encoding utf8
sqlcmd -S $srv -E -d DbSyncTest_Target -b -I -i "$s\drift.sql" | Out-Null
$fp = "$t\02_Programmables\01_Functions\dbo.fn_Prefix.sql"; (Get-Content $fp -Raw).Replace("N'C-'", "N'CASE-'") | Set-Content $fp -NoNewline -Encoding utf8
$lq = "$t\02_Programmables\03_StoredProcedures\dbo.LegacyQuoted.sql"; (Get-Content $lq -Raw).Replace('"double quoted string"', '"changed in the repo"') | Set-Content $lq -NoNewline -Encoding utf8

$o = Run 'check reports drift' 1 @('check') $csTarget
Assert 'check: M GetCases' ($o -match 'M 02_Programmables/03_StoredProcedures/dbo.GetCases.sql')
Assert 'check: M Customer' ($o -match 'M 01_ddl/04_Tables/dbo.Customer.sql')
Assert 'check: A HotfixReport' ($o -match 'A 02_Programmables/03_StoredProcedures/dbo.HotfixReport.sql')
Assert 'check: D NewName' ($o -match 'D 02_Programmables/03_StoredProcedures/dbo.NewName.sql')
Assert 'check: C LegacyQuoted' ($o -match 'C 02_Programmables/03_StoredProcedures/dbo.LegacyQuoted.sql')
Assert 'check: r fn_Prefix' ($o -match 'r 02_Programmables/01_Functions/dbo.fn_Prefix.sql')
Run 'deploy blocked by drift' 3 @('deploy') $csTarget | Out-Null
Run 'pull with one conflict' 2 @('pull') $csTarget | Out-Null
Assert 'pull kept pending repo change' ((Get-Content $fp -Raw) -match 'CASE-')
Assert 'pull took server hotfix' ((Get-Content "$t\02_Programmables\03_StoredProcedures\dbo.GetCases.sql" -Raw) -match 'hotfix made directly')
Assert 'pull removed dropped proc' (-not (Test-Path "$t\02_Programmables\03_StoredProcedures\dbo.NewName.sql"))
Assert 'pull kept conflicting repo file' ((Get-Content $lq -Raw) -match 'changed in the repo')
Copy-Item "$t\.dbsync\conflicts\02_Programmables\03_StoredProcedures\dbo.LegacyQuoted.sql" $lq -Force
Run 'pull after resolving' 0 @('pull') $csTarget | Out-Null
Run 'deploy after pull' 0 @('deploy') $csTarget | Out-Null
Run 'check clean after deploy' 0 @('check') $csTarget | Out-Null
Assert 'fn_Prefix deployed' ((Sql DbSyncTest_Target "SELECT dbo.fn_Prefix(N'x')") -eq 'CASE-x')

# ---- resolve: merge a conflict in the repo, record it, let deploy apply the merged version
function SqlBatch($db, $text) { $f = "$s\batch.sql"; $text | Set-Content $f -Encoding utf8; sqlcmd -S $srv -E -d $db -b -I -i $f | Out-Null }
$hr = "$t\02_Programmables\03_StoredProcedures\dbo.HotfixReport.sql"
$hrRel = '02_Programmables/03_StoredProcedures/dbo.HotfixReport.sql'
$hrRes = "$t\_resolved\02_Programmables\03_StoredProcedures\dbo.HotfixReport.sql.json"
$hrOriginal = Get-Content $hr -Raw
SqlBatch DbSyncTest_Target "CREATE OR ALTER PROCEDURE dbo.HotfixReport AS SELECT COUNT(*) AS n, 'server' AS src FROM dbo.Customer;"
$hrOriginal.Replace('AS n FROM', "AS n, 'repo' AS fromRepo FROM") | Set-Content $hr -NoNewline -Encoding utf8
$o = Run 'resolve: check shows the conflict' 1 @('check') $csTarget
Assert 'resolve: C HotfixReport' ($o -match "C $hrRel")
Run 'resolve: pull reports conflict' 2 @('pull') $csTarget | Out-Null
Assert 'resolve: conflict file written' (Test-Path "$t\.dbsync\conflicts\02_Programmables\03_StoredProcedures\dbo.HotfixReport.sql")
$merged = $hrOriginal.Replace('AS n FROM', "AS n, 'server' AS src, 'repo' AS fromRepo FROM")
$merged | Set-Content $hr -NoNewline -Encoding utf8
Run 'resolve: merged file alone still conflicts' 2 @('pull') $csTarget | Out-Null
Run 'resolve: deploy still blocked before resolve' 3 @('deploy') $csTarget | Out-Null
Run 'resolve: no target refused' 4 @('resolve') $csTarget | Out-Null
Run 'resolve: script not in conflict refused' 4 @('resolve', 'dbo.GetCases') $csTarget | Out-Null
Run 'resolve: unknown script refused' 4 @('resolve', 'dbo.NoSuchThing') $csTarget | Out-Null
Run 'resolve: dry run' 0 @('resolve', 'dbo.HotfixReport', '--dry-run') $csTarget | Out-Null
Assert 'resolve: dry run wrote nothing' (-not (Test-Path $hrRes))
Run 'resolve HotfixReport' 0 @('resolve', 'dbo.HotfixReport') $csTarget | Out-Null
Assert 'resolve: resolution file written' (Test-Path $hrRes)
Assert 'resolve: conflict file removed' (-not (Test-Path "$t\.dbsync\conflicts\02_Programmables\03_StoredProcedures\dbo.HotfixReport.sql"))
Assert 'resolve: records the database name' ((Get-Content $hrRes -Raw) -match '"database": "DbSyncTest_Target"')
$o = Run 'resolve: check is clean (R, not drift)' 0 @('check') $csTarget
Assert 'resolve: check lists R' ($o -match "R $hrRel")
Run 'resolve: pull no longer conflicts' 0 @('pull') $csTarget | Out-Null
Assert 'resolve: pull kept merged file' ((Get-Content $hr -Raw) -match 'fromRepo')
Assert 'resolve: pull kept live resolution' (Test-Path $hrRes)
Run 'resolve: again is a no-op' 0 @('resolve', 'dbo.HotfixReport') $csTarget | Out-Null

# edited after resolve: the resolution no longer covers the file
($merged + "`r`n-- edited after resolve") | Set-Content $hr -NoNewline -Encoding utf8
$o = Run 'resolve: edit after resolve blocks deploy' 3 @('deploy') $csTarget
Assert 'resolve: says resolution is stale' ($o -match 'resolution is stale')
$merged | Set-Content $hr -NoNewline -Encoding utf8

# the database changes again after resolve: blocked until resolved again (by path this time)
SqlBatch DbSyncTest_Target "CREATE OR ALTER PROCEDURE dbo.HotfixReport AS SELECT COUNT(*) AS n, 'server again' AS src FROM dbo.Customer;"
$o = Run 'resolve: new server change blocks deploy' 3 @('deploy') $csTarget
Assert 'resolve: says object changed again' ($o -match 'changed in the database again')
Run 'resolve: by path appends a version' 0 @('resolve', $hrRel) $csTarget | Out-Null
Assert 'resolve: two server versions recorded' (((Get-Content $hrRes -Raw | ConvertFrom-Json).serverVersions).Count -eq 2)

$o = Run 'resolve: deploy applies merged version' 0 @('deploy') $csTarget
Assert 'resolve: deploy lists the override' ($o -match "R $hrRel")
Assert 'resolve: server has merged procedure' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.HotfixReport') AND definition LIKE '%fromRepo%'") -eq '1')
Run 'resolve: check clean after deploy' 0 @('check') $csTarget | Out-Null
Run 'resolve: pull after deploy' 0 @('pull') $csTarget | Out-Null
Assert 'resolve: deployed resolution kept (another environment may need it)' (Test-Path $hrRes)

# the next real change to the script makes the resolution dead; pull removes it
$merged.Replace("'repo' AS fromRepo", "'repo v2' AS fromRepo") | Set-Content $hr -NoNewline -Encoding utf8
Run 'resolve: deploy next change' 0 @('deploy') $csTarget | Out-Null
$o = Run 'resolve: pull prunes dead resolution' 0 @('pull') $csTarget
Assert 'resolve: dead resolution removed' (-not (Test-Path $hrRes))
Assert 'resolve: empty _resolved folders tidied' (-not (Test-Path "$t\_resolved\02_Programmables"))
Run 'resolve: check clean at the end' 0 @('check') $csTarget | Out-Null

# ---- hand edits to an index and a table type, without touching the signature literals
$ix = "$t\04_design\02_Indexes\dbo.Case.sql"; (Get-Content $ix -Raw).Replace('INCLUDE ([Ref])', 'INCLUDE ([Ref], [CustomerID])') | Set-Content $ix -NoNewline -Encoding utf8
$ty = "$t\01_ddl\02_Types\dbo.IdList.sql"; (Get-Content $ty -Raw).Replace("[Note] NVARCHAR(50) NULL,", "[Note] NVARCHAR(50) NULL,`r`n        [Extra] INT NULL,") | Set-Content $ty -NoNewline -Encoding utf8
$o = Run 'deploy hand-edited index + type' 0 @('deploy') $csTarget
Assert 'type change re-ran dependent proc' ($o -match 're-running 02_Programmables/03_StoredProcedures/dbo.GetCases.sql')
Assert 'index now includes CustomerID' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id=ic.object_id AND i.index_id=ic.index_id JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE i.name='IX_Case_Status' AND ic.is_included_column=1") -eq '2')
Assert 'type has Extra column' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.columns c JOIN sys.table_types tt ON tt.type_table_object_id=c.object_id WHERE tt.name='IdList' AND c.name='Extra'") -eq '1')
Assert 'GetCases exists again' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.procedures WHERE name='GetCases'") -eq '1')
$o = Run 'check after hand edits' 0 @('check') $csTarget
Run 'pull normalises formatting' 0 @('pull') $csTarget | Out-Null
$o = Run 'deploy after normalise' 0 @('deploy') $csTarget
Run 'final check' 0 @('check') $csTarget | Out-Null

# ---- all-or-nothing deploy: a failure in the last script rolls back everything before it
$cu = "$t\01_ddl\04_Tables\dbo.Customer.sql"
$cuOriginal = Get-Content $cu -Raw
$cuOriginal.Replace("IF COL_LENGTH(N'[dbo].[Customer]', N'Email') IS NULL", "IF COL_LENGTH(N'[dbo].[Customer]', N'Mobile') IS NULL`r`n    ALTER TABLE [dbo].[Customer] ADD [Mobile] NVARCHAR(30) NULL;`r`nIF COL_LENGTH(N'[dbo].[Customer]', N'Email') IS NULL") | Set-Content $cu -NoNewline -Encoding utf8
"CREATE OR ALTER PROCEDURE dbo.RollbackProbe AS SELECT 1 AS x;`r`nGO" | Set-Content "$t\02_Programmables\03_StoredProcedures\dbo.RollbackProbe.sql" -Encoding utf8
"UPDATE dbo.DropdownValues SET Label = N'must not stick' WHERE Id = 1;" | Set-Content "$t\03_Dml\zz_update_label.sql" -Encoding utf8
"SELECT 1 / 0 AS boom;" | Set-Content "$t\05_data_fixations\2026-12-03_fails.sql" -Encoding utf8
$journalBefore = Sql DbSyncTest_Target "SELECT COUNT(*) FROM dbsync.DeployJournal"
$labelBefore = Sql DbSyncTest_Target "SELECT Label FROM dbo.DropdownValues WHERE Id = 1"
$o = Run 'deploy with failing last script' 5 @('deploy') $csTarget
Assert 'reports full rollback' ($o -match 'rolled back - nothing was committed')
Assert 'rollback: new column absent' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customer') AND name = 'Mobile'") -eq '0')
Assert 'rollback: new procedure absent' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.procedures WHERE name = 'RollbackProbe'") -eq '0')
Assert 'rollback: data change undone' ((Sql DbSyncTest_Target "SELECT Label FROM dbo.DropdownValues WHERE Id = 1") -eq $labelBefore)
Assert 'rollback: no journal rows added' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM dbsync.DeployJournal") -eq $journalBefore)

# transaction statements inside a script are refused up front in single-transaction mode
"BEGIN TRAN; UPDATE dbo.DropdownValues SET Label = Label WHERE Id = 3; COMMIT;" | Set-Content "$t\05_data_fixations\2026-12-03_fails.sql" -Encoding utf8
$o = Run 'script with BEGIN TRAN/COMMIT refused' 4 @('deploy') $csTarget
Assert 'names the offending script' ($o -match '2026-12-03_fails.sql: BEGIN TRAN, COMMIT')
Run 'per-script mode allows it (dry run)' 0 @('deploy', '--dry-run', '--transaction-per-script') $csTarget | Out-Null

# per-script mode keeps what succeeded before the failure
"SELECT 1 / 0 AS boom;" | Set-Content "$t\05_data_fixations\2026-12-03_fails.sql" -Encoding utf8
Run 'per-script deploy with failing last script' 5 @('deploy', '--transaction-per-script') $csTarget | Out-Null
Assert 'per-script: earlier column committed' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customer') AND name = 'Mobile'") -eq '1')

# clean up and confirm a normal deploy of the rest succeeds
Remove-Item "$t\05_data_fixations\2026-12-03_fails.sql"
Set-Content "$t\03_Dml\zz_update_label.sql" "UPDATE dbo.DropdownValues SET Label = Label WHERE Id = 1;" -Encoding utf8
Run 'deploy after removing the failing script' 0 @('deploy') $csTarget | Out-Null
Run 'pull after rollback tests' 0 @('pull') $csTarget | Out-Null
Run 'deploy after pull (rollback tests)' 0 @('deploy') $csTarget | Out-Null
Run 'check after rollback tests' 0 @('check') $csTarget | Out-Null

# procedures that manage their own transactions deploy fine inside the single deploy transaction
@"
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
CREATE OR ALTER PROCEDURE [dbo].[TxProc] AS
BEGIN
    SET NOCOUNT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        UPDATE dbo.DropdownValues SET Label = Label WHERE Id = 1;
        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
    SELECT 'ok' AS result;
END
GO
"@ | Set-Content "$t\02_Programmables\03_StoredProcedures\dbo.TxProc.sql" -Encoding utf8
@"
CREATE OR ALTER PROCEDURE dbo.TxHelper AS
BEGIN
    BEGIN TRAN; SELECT 1 AS x; COMMIT;
END
GO
UPDATE dbo.DropdownValues SET Label = N'via fixation' WHERE Id = 3;
"@ | Set-Content "$t\05_data_fixations\2026-12-04_proc_with_tx.sql" -Encoding utf8
Run 'deploy procedures containing BEGIN TRAN/COMMIT/ROLLBACK' 0 @('deploy') $csTarget | Out-Null
Assert 'TxProc executes' ((Sql DbSyncTest_Target "EXEC dbo.TxProc") -eq 'ok')
Assert 'proc created from a fixation script' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.procedures WHERE name = 'TxHelper'") -eq '1')
Assert 'fixation statement after the proc ran' ((Sql DbSyncTest_Target "SELECT Label FROM dbo.DropdownValues WHERE Id = 3") -eq 'via fixation')
Run 'pull absorbs TxHelper' 0 @('pull') $csTarget | Out-Null
Run 'deploy after absorbing TxHelper' 0 @('deploy') $csTarget | Out-Null
Run 'check after transaction-proc tests' 0 @('check') $csTarget | Out-Null

# ---- column rename: guarded sp_rename in the manual-before section + the new name in the generated section
Sql DbSyncTest_Target "INSERT dbo.Customer (Name, Code, Rate) VALUES (N'Rename probe', 'RN-1', 2.5)" | Out-Null
$rn = "$t\01_ddl\04_Tables\dbo.Customer.sql"
$c = (Get-Content $rn -Raw -Encoding utf8) -replace '(?s)-- <dbsync:manual-before>.*?-- </dbsync:manual-before>\r?\n', ''
$pre = "-- <dbsync:manual-before>`r`nIF COL_LENGTH(N'[dbo].[Customer]', N'Rate') IS NOT NULL AND COL_LENGTH(N'[dbo].[Customer]', N'RateValue') IS NULL`r`n    EXEC sp_rename N'[dbo].[Customer].[Rate]', N'RateValue', 'COLUMN';`r`n-- </dbsync:manual-before>`r`n"
$gi = $c.IndexOf('-- <dbsync:generated>')
$c = $c.Substring(0, $gi) + $pre + $c.Substring($gi).Replace('[Rate]', '[RateValue]').Replace("N'Rate')", "N'RateValue')")
Set-Content $rn $c -NoNewline -Encoding utf8
Run 'deploy column rename' 0 @('deploy') $csTarget | Out-Null
Assert 'rename: RateValue exists, Rate gone' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customer') AND name IN ('Rate','RateValue')") -eq '1' -and (Sql DbSyncTest_Target "SELECT COL_LENGTH('dbo.Customer','RateValue')") -ne 'NULL')
Assert 'rename: data kept' ((Sql DbSyncTest_Target "SELECT RateValue FROM dbo.Customer WHERE Code = 'RN-1'") -eq '2.5')
Run 'rename is re-runnable' 0 @('deploy', '--rerun-all') $csTarget | Out-Null
Run 'check after rename' 0 @('check') $csTarget | Out-Null
Run 'pull after rename' 0 @('pull') $csTarget | Out-Null
Assert 'pull kept manual-before section' ((Get-Content $rn -Raw) -match "sp_rename N'\[dbo\]\.\[Customer\]\.\[Rate\]'")

# ---- run-once scripts
"UPDATE dbo.DropdownValues SET Label = N'fixed' WHERE Id = 2;" | Set-Content "$t\05_data_fixations\2026-12-03_fix_label.sql" -Encoding utf8
Run 'deploy run-once fixation' 0 @('deploy') $csTarget | Out-Null
Assert 'fixation applied' ((Sql DbSyncTest_Target "SELECT Label FROM dbo.DropdownValues WHERE Id = 2") -eq 'fixed')
"UPDATE dbo.DropdownValues SET Label = N'fixed2' WHERE Id = 2;" | Set-Content "$t\05_data_fixations\2026-12-03_fix_label.sql" -Encoding utf8
Run 'edited run-once script is rejected' 4 @('deploy') $csTarget | Out-Null

# ---- baseline an existing database (the source) and verify a no-op deploy
Remove-Item "$t\05_data_fixations\2026-12-03_fix_label.sql"
Run 'baseline source refuses mismatch' 4 @('baseline') $csSource | Out-Null
# the run-once fixation above edited a reference-data row: that is drift on the reference-data file
$o = Run 'fixation edit of reference data shows as drift' 1 @('check') $csTarget
Assert 'fixation edit: M DropdownValues' ($o -match 'M 03_Dml/dbo.DropdownValues.sql')
Run 'fixation edit: pull' 0 @('pull') $csTarget | Out-Null
Run 'fixation edit: deploy' 0 @('deploy') $csTarget | Out-Null
Run 'target clean before edge-case tests' 0 @('check') $csTarget | Out-Null

# ---- --skip-drift-check overwrites a server change
$tp = "$t\02_Programmables\03_StoredProcedures\dbo.TxProc.sql"
SqlBatch DbSyncTest_Target "CREATE OR ALTER PROCEDURE [dbo].[TxProc] AS SELECT 'server' AS result;"
(Get-Content $tp -Raw).Replace("SELECT 'ok' AS result;", "SELECT 'ok' AS result, 'repo' AS src;") | Set-Content $tp -NoNewline -Encoding utf8
Run 'skip-drift: blocked without the flag' 3 @('deploy') $csTarget | Out-Null
Run 'skip-drift: deploy --skip-drift-check' 0 @('deploy', '--skip-drift-check') $csTarget | Out-Null
Assert 'skip-drift: repo version won' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.TxProc') AND definition LIKE '%''repo'' AS src%'") -eq '1')
Run 'skip-drift: check clean' 0 @('check') $csTarget | Out-Null

# ---- run-once scripts: never re-run by --rerun-all; --accept-changed-once records without running
$probe = "$t\05_data_fixations\2026-12-08_probe.sql"
"IF OBJECT_ID(N'dbo.RunOnceProbe_temp') IS NULL CREATE TABLE dbo.RunOnceProbe_temp (Id int IDENTITY(1,1) NOT NULL);`r`nINSERT dbo.RunOnceProbe_temp DEFAULT VALUES;" | Set-Content $probe -Encoding utf8
Run 'run-once: first deploy runs it' 0 @('deploy') $csTarget | Out-Null
Assert 'run-once: ran once' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM dbo.RunOnceProbe_temp") -eq '1')
Run 'run-once: --rerun-all' 0 @('deploy', '--rerun-all') $csTarget | Out-Null
Assert 'run-once: not re-run by --rerun-all' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM dbo.RunOnceProbe_temp") -eq '1')
Add-Content $probe "`r`nINSERT dbo.RunOnceProbe_temp DEFAULT VALUES;" -Encoding utf8
Run 'run-once: edited script refused' 4 @('deploy') $csTarget | Out-Null
$o = Run 'run-once: --accept-changed-once' 0 @('deploy', '--accept-changed-once') $csTarget
Assert 'run-once: listed as accepted' ($o -match '= 05_data_fixations/2026-12-08_probe.sql \(accepted, not run\)')
Assert 'run-once: accepted content did not run' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM dbo.RunOnceProbe_temp") -eq '1')
Assert 'run-once: journal says accepted' ((Sql DbSyncTest_Target "SELECT TOP 1 Action FROM dbsync.DeployJournal WHERE ScriptPath = '05_data_fixations/2026-12-08_probe.sql' ORDER BY Id DESC") -eq 'accepted')
$o = Run 'run-once: nothing left to deploy' 0 @('deploy') $csTarget
Assert 'run-once: no-op after accept' ($o -match 'Nothing to deploy')

# ---- line endings, BOM and trailing spaces don't count as changes (git autocrlf, editors)
$fp = "$t\02_Programmables\01_Functions\dbo.fn_Prefix.sql"
$lf = ([IO.File]::ReadAllText($fp) -replace "`r`n", "`n") -replace "`n", "   `n"
[IO.File]::WriteAllText($fp, $lf, (New-Object Text.UTF8Encoding($false)))
$o = Run 'normalise: LF, no BOM, trailing spaces' 0 @('deploy') $csTarget
Assert 'normalise: not treated as a change' ($o -match 'Nothing to deploy')

# ---- a .sql file outside the known folders is ignored, with a warning
New-Item -ItemType Directory -Force "$t\misc" | Out-Null
"SELECT 1 / 0;" | Set-Content "$t\misc\stray.sql" -Encoding utf8
$o = Run 'stray file: deploy ignores it' 0 @('deploy') $csTarget
Assert 'stray file: warned' ($o -match 'misc/stray.sql is outside the known folders')
Remove-Item -Recurse -Force "$t\misc"

# ---- deleting a file never drops the object
$th = "$t\02_Programmables\03_StoredProcedures\dbo.TxHelper.sql"
Move-Item $th "$s\TxHelper.sql.bak" -Force
$o = Run 'removed from repo: not drift' 0 @('check') $csTarget
Assert 'removed from repo: listed as -' ($o -match '- 02_Programmables/03_StoredProcedures/dbo.TxHelper.sql')
$o = Run 'removed from repo: deploy does nothing' 0 @('deploy') $csTarget
Assert 'removed from repo: object still exists' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.procedures WHERE name = 'TxHelper'") -eq '1')
Move-Item "$s\TxHelper.sql.bak" $th -Force

# ---- pull keeps the manual section when it rewrites the generated one
$ca = "$t\01_ddl\04_Tables\dbo.Case.sql"
(Get-Content $ca -Raw -Encoding utf8).Replace("-- </dbsync:manual>", "-- keep me: hand-written`r`n-- </dbsync:manual>") | Set-Content $ca -NoNewline -Encoding utf8
Run 'manual: deploy edited manual section' 0 @('deploy') $csTarget | Out-Null
Sql DbSyncTest_Target "ALTER TABLE dbo.[Case] ADD Notes nvarchar(100) NULL" | Out-Null
$o = Run 'manual: server column is drift' 1 @('check') $csTarget
Assert 'manual: M Case' ($o -match 'M 01_ddl/04_Tables/dbo.Case.sql')
Run 'manual: pull' 0 @('pull') $csTarget | Out-Null
$c = Get-Content $ca -Raw -Encoding utf8
Assert 'manual: generated section updated' ($c -match "N'Notes'")
Assert 'manual: manual section kept' ($c -match 'keep me: hand-written')
Run 'manual: deploy after pull' 0 @('deploy') $csTarget | Out-Null
Run 'manual: check clean' 0 @('check') $csTarget | Out-Null

# ---- a file without markers is never overwritten by pull
$gr = "$t\01_ddl\04_Tables\Gateway.Route.sql"
((Get-Content $gr -Encoding utf8) | Where-Object { $_ -notmatch '^-- </?dbsync:' }) -join "`r`n" | Set-Content $gr -Encoding utf8
Run 'markers: deploy marker-less file' 0 @('deploy') $csTarget | Out-Null
Sql DbSyncTest_Target "ALTER TABLE Gateway.Route ADD Notes nvarchar(100) NULL" | Out-Null
$o = Run 'markers: pull refuses to overwrite' 2 @('pull') $csTarget
Assert 'markers: says markers are missing' ($o -match 'has no <dbsync:generated> markers')
Assert 'markers: file left alone' (-not ((Get-Content $gr -Raw) -match "N'Notes'"))
Copy-Item "$t\.dbsync\conflicts\01_ddl\04_Tables\Gateway.Route.sql" $gr -Force
Run 'markers: pull after restoring' 0 @('pull') $csTarget | Out-Null
Run 'markers: deploy after restoring' 0 @('deploy') $csTarget | Out-Null
Run 'markers: check clean' 0 @('check') $csTarget | Out-Null

# ---- excluded objects are ignored; encrypted modules only warn
Sql DbSyncTest_Target "CREATE TABLE dbo.Scratch_temp (Id int)" | Out-Null
$o = Run 'exclude: excluded table is not drift' 0 @('check') $csTarget
Assert 'exclude: not listed' ($o -notmatch 'Scratch_temp')
SqlBatch DbSyncTest_Target "CREATE PROCEDURE dbo.Secret WITH ENCRYPTION AS SELECT 1 AS x;"
$o = Run 'encrypted: not drift' 0 @('check') $csTarget
Assert 'encrypted: warned' ($o -match 'Secret.*encrypted')
SqlBatch DbSyncTest_Target "DROP PROCEDURE dbo.Secret;"

# ---- re-creating an indexed view re-runs its index file
$vw = "$t\02_Programmables\02_Views\dbo.vwCustomerCount.sql"
(Get-Content $vw -Raw -Encoding utf8).Replace('COUNT_BIG(*) AS Cnt', 'COUNT_BIG(*) AS Cnt /* v2 */') | Set-Content $vw -NoNewline -Encoding utf8
$o = Run 'indexed view: deploy' 0 @('deploy') $csTarget
Assert 'indexed view: index file re-run' ($o -match 're-running 04_design/02_Indexes/dbo.vwCustomerCount.sql')
Assert 'indexed view: index exists' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.indexes WHERE name = 'IXV_CustomerCount'") -eq '1')
Run 'indexed view: check clean' 0 @('check') $csTarget | Out-Null

# ---- reference data changed on the server is drift, and pull brings it back
Sql DbSyncTest_Target "UPDATE dbo.DropdownValues SET Label = N'changed on server' WHERE Id = 2" | Out-Null
$o = Run 'refdata: server edit is drift' 1 @('check') $csTarget
Assert 'refdata: M DropdownValues' ($o -match 'M 03_Dml/dbo.DropdownValues.sql')
Run 'refdata: pull' 0 @('pull') $csTarget | Out-Null
Assert 'refdata: script has the new label' ((Get-Content "$t\03_Dml\dbo.DropdownValues.sql" -Raw -Encoding utf8) -match 'changed on server')
Run 'refdata: deploy' 0 @('deploy') $csTarget | Out-Null
Run 'refdata: check clean' 0 @('check') $csTarget | Out-Null

# ---- a second deploy while one holds the lock is refused
Add-Content "$t\03_Dml\zz_update_label.sql" "`r`n-- lock test" -Encoding utf8
$lock = New-Object System.Data.SqlClient.SqlConnection("$csTarget;Pooling=false")   # no pooling: Close() must end the session and its lock
$lock.Open()
$cmd = $lock.CreateCommand(); $cmd.CommandText = "EXEC sp_getapplock @Resource = N'dbsync-deploy', @LockMode = 'Exclusive', @LockOwner = 'Session'"; $cmd.ExecuteNonQuery() | Out-Null
$o = Run 'lock: concurrent deploy refused' 4 @('deploy') $csTarget
Assert 'lock: says another deploy is running' ($o -match 'Another dbsync deploy is running')
$lock.Close()
Run 'lock: deploy after release' 0 @('deploy') $csTarget | Out-Null

# ---- generator warnings for things it can't fully script
Sql DbSyncTest_Target "CREATE TABLE dbo.Audit_hist (Id int NOT NULL PRIMARY KEY, ValidFrom datetime2 GENERATED ALWAYS AS ROW START NOT NULL, ValidTo datetime2 GENERATED ALWAYS AS ROW END NOT NULL, PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.Audit_histHistory))" | Out-Null
$o = Run 'warning: temporal table (new objects = drift)' 1 @('check') $csTarget
Assert 'warning: temporal versioning not scripted' ($o -match 'Audit_hist.*system-versioned')
Sql DbSyncTest_Target "ALTER TABLE dbo.Audit_hist SET (SYSTEM_VERSIONING = OFF); DROP TABLE dbo.Audit_hist; DROP TABLE dbo.Audit_histHistory;" | Out-Null
Sql DbSyncTest_Target "ALTER TABLE dbo.Customer ADD PrefCode AS dbo.fn_Prefix(Code)" | Out-Null
$o = Run 'warning: computed column from a function (drift)' 1 @('check') $csTarget
Assert 'warning: function-based computed column' ($o -match 'computed from a function')
Sql DbSyncTest_Target "ALTER TABLE dbo.Customer DROP COLUMN PrefCode" | Out-Null
Run 'warning: check clean after cleanup' 0 @('check') $csTarget | Out-Null

# ---- statements SQL Server refuses inside a transaction are caught before anything runs
"ALTER DATABASE CURRENT SET RECOVERY SIMPLE;`r`nGO`r`nBACKUP LOG [x] TO DISK = 'nul';" | Set-Content "$t\05_data_fixations\2026-12-08_not_transactional.sql" -Encoding utf8
$o = Run 'pre-check: ALTER DATABASE / BACKUP refused (even in dry run)' 4 @('deploy', '--dry-run') $csTarget
Assert 'pre-check: names both statements' ($o -match '2026-12-08_not_transactional.sql: ALTER DATABASE, BACKUP')
Remove-Item "$t\05_data_fixations\2026-12-08_not_transactional.sql"
"-- BEGIN TRAN in a comment`r`nPRINT 'COMMIT in a string';" | Set-Content "$t\03_Dml\zz_tx_words_in_comments.sql" -Encoding utf8
Run 'pre-check: transaction words in comments and strings are fine' 0 @('deploy') $csTarget | Out-Null

# ---- more resolve cases
# a table conflict: server and repo each add a column; the merge keeps both
$cu = "$t\01_ddl\04_Tables\dbo.Customer.sql"
$guard = "IF COL_LENGTH(N'[dbo].[Customer]', N'Email') IS NULL"
$repoCol = "IF COL_LENGTH(N'[dbo].[Customer]', N'RepoCol') IS NULL`r`n    ALTER TABLE [dbo].[Customer] ADD [RepoCol] INT NULL;`r`n"
Sql DbSyncTest_Target "ALTER TABLE dbo.Customer ADD ServerCol int NULL" | Out-Null
(Get-Content $cu -Raw -Encoding utf8).Replace($guard, $repoCol + $guard) | Set-Content $cu -NoNewline -Encoding utf8
$o = Run 'resolve table: check shows conflict' 1 @('check') $csTarget
Assert 'resolve table: C Customer' ($o -match 'C 01_ddl/04_Tables/dbo.Customer.sql')
Assert 'resolve table: check suggests resolve' ($o -match "dbsync resolve")
Run 'resolve table: pull conflict' 2 @('pull') $csTarget | Out-Null
(Get-Content "$t\.dbsync\conflicts\01_ddl\04_Tables\dbo.Customer.sql" -Raw -Encoding utf8).Replace($guard, $repoCol + $guard) | Set-Content $cu -NoNewline -Encoding utf8
$o = Run 'resolve table: by name (matches table + design files)' 0 @('resolve', 'dbo.Customer') $csTarget
Assert 'resolve table: only the conflicting file resolved' (($o -match 'Resolved 1 conflict') -and (Test-Path "$t\_resolved\01_ddl\04_Tables\dbo.Customer.sql.json") -and -not (Test-Path "$t\_resolved\04_design"))
Run 'resolve table: deploy' 0 @('deploy') $csTarget | Out-Null
Assert 'resolve table: both columns exist' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customer') AND name IN ('RepoCol', 'ServerCol')") -eq '2')
Run 'resolve table: check clean' 0 @('check') $csTarget | Out-Null
Run 'resolve table: pull normalises' 0 @('pull') $csTarget | Out-Null

# an object created on the server with the name of a new repo file (never deployed by dbsync), resolved by absolute path
$sn = "$t\02_Programmables\03_StoredProcedures\dbo.SameName.sql"
"CREATE OR ALTER PROCEDURE dbo.SameName AS SELECT 'repo' AS v;`r`nGO" | Set-Content $sn -Encoding utf8
SqlBatch DbSyncTest_Target "CREATE PROCEDURE dbo.SameName AS SELECT 'server' AS v;"
$o = Run 'resolve new: check shows conflict' 1 @('check') $csTarget
Assert 'resolve new: C SameName' ($o -match 'C 02_Programmables/03_StoredProcedures/dbo.SameName.sql')
$o = Run 'resolve new: deploy blocked' 3 @('deploy') $csTarget
Assert 'resolve new: hint says never deployed and no resolution' ($o -match 'never deployed by dbsync; no _resolved/02_Programmables/03_StoredProcedures/dbo.SameName.sql.json - was it committed')
Run 'resolve new: by absolute path' 0 @('resolve', $sn) $csTarget | Out-Null
Run 'resolve new: deploy' 0 @('deploy') $csTarget | Out-Null
Assert 'resolve new: repo version deployed' ((Sql DbSyncTest_Target "SELECT COUNT(*) FROM sys.sql_modules WHERE object_id = OBJECT_ID('dbo.SameName') AND definition LIKE '%''repo'' AS v%'") -eq '1')

# a wildcard resolves several conflicts at once
foreach ($n in 'WildA', 'WildB') {
    "CREATE OR ALTER PROCEDURE dbo.$n AS SELECT 'repo' AS v;`r`nGO" | Set-Content "$t\02_Programmables\03_StoredProcedures\dbo.$n.sql" -Encoding utf8
    SqlBatch DbSyncTest_Target "CREATE PROCEDURE dbo.$n AS SELECT 'server' AS v;"
}
$o = Run 'resolve wildcard: dbo.Wild*' 0 @('resolve', 'dbo.Wild*') $csTarget
Assert 'resolve wildcard: both resolved' (($o -match 'Resolved 2 conflict') -and (Test-Path "$t\_resolved\02_Programmables\03_StoredProcedures\dbo.WildA.sql.json") -and (Test-Path "$t\_resolved\02_Programmables\03_StoredProcedures\dbo.WildB.sql.json"))
Run 'resolve wildcard: deploy' 0 @('deploy') $csTarget | Out-Null

# deleting a resolved script makes its resolution dead; --dry-run only reports it
$wbRes = "$t\_resolved\02_Programmables\03_StoredProcedures\dbo.WildB.sql.json"
Remove-Item "$t\02_Programmables\03_StoredProcedures\dbo.WildB.sql"
$o = Run 'resolve dead: pull --dry-run' 0 @('pull', '--dry-run') $csTarget
Assert 'resolve dead: dry run reports, keeps file' (($o -match 'Would remove 1 resolution') -and (Test-Path $wbRes))
$o = Run 'resolve dead: pull' 0 @('pull') $csTarget
Assert 'resolve dead: resolution of deleted script removed' (-not (Test-Path $wbRes))
Assert 'resolve dead: live resolution kept' (Test-Path "$t\_resolved\02_Programmables\03_StoredProcedures\dbo.WildA.sql.json")
Assert 'resolve dead: pull reformatted WildA and carried its resolution over' ($o -match '_resolved/02_Programmables/03_StoredProcedures/dbo.WildA.sql.json updated for the reformatted file')
# prove the carried-over resolution still works where the merged file is not deployed yet: an un-deployed copy of the server state
$wa = "$t\02_Programmables\03_StoredProcedures\dbo.WildA.sql"
$waRes = "$t\_resolved\02_Programmables\03_StoredProcedures\dbo.WildA.sql.json"
SqlBatch DbSyncTest_Target "CREATE OR ALTER PROCEDURE dbo.WildA AS SELECT 'server' AS v;"
Sql DbSyncTest_Target "UPDATE dbsync.DeployJournal SET FileHash = REPLICATE('0', 64) WHERE Id = (SELECT MAX(Id) FROM dbsync.DeployJournal WHERE ScriptPath = '02_Programmables/03_StoredProcedures/dbo.WildA.sql')" | Out-Null
$o = Run 'resolve carried: like Live, conflict is accepted' 0 @('check') $csTarget
Assert 'resolve carried: shows R' ($o -match 'R 02_Programmables/03_StoredProcedures/dbo.WildA.sql')
Run 'resolve carried: deploy' 0 @('deploy') $csTarget | Out-Null

# a damaged resolution file is reported, not ignored
"{ not json" | Set-Content "$t\_resolved\broken.sql.json" -Encoding utf8
$o = Run 'resolve corrupt: check refuses' 4 @('check') $csTarget
Assert 'resolve corrupt: names the file' ($o -match '_resolved/broken.sql.json is not valid JSON')
Remove-Item "$t\_resolved\broken.sql.json"
Run 'resolve: check clean at the end' 0 @('check') $csTarget | Out-Null

# ---- a fresh database: dry run, un-baselined drift ("?"), baseline, re-baseline
$t2 = "$s\TenantDatabase_fresh"
if (Test-Path $t2) { Remove-Item -Recurse -Force $t2 }
Copy-Item -Recurse $t $t2
foreach ($d in '.dbsync', '_resolved') { if (Test-Path "$t2\$d") { Remove-Item -Recurse -Force "$t2\$d" } }
$folder = $t2
$o = Run 'fresh: deploy --dry-run' 0 @('deploy', '--dry-run') $csFresh
Assert 'fresh: dry run created nothing (no journal, no tables)' ((Sql DbSyncTest_Fresh "SELECT COUNT(*) FROM sys.tables") -eq '0')
Run 'fresh: deploy' 0 @('deploy') $csFresh | Out-Null
Run 'fresh: check clean' 0 @('check') $csFresh | Out-Null
Run 'fresh: pull normalises hand-written files' 0 @('pull') $csFresh | Out-Null
Run 'fresh: deploy normalised files' 0 @('deploy') $csFresh | Out-Null
Sql DbSyncTest_Fresh "DROP TABLE dbsync.DeployJournal" | Out-Null
$o = Run 'fresh: check without journal (in sync)' 0 @('check') $csFresh
Assert 'fresh: notes the missing journal' ($o -match 'No deploy journal')
SqlBatch DbSyncTest_Fresh "CREATE OR ALTER PROCEDURE dbo.LegacyQuoted AS SELECT 'changed on fresh' AS s;"
$o = Run 'fresh: no journal + difference = drift' 1 @('check') $csFresh
Assert 'fresh: ? LegacyQuoted' ($o -match '\? 02_Programmables/03_StoredProcedures/dbo.LegacyQuoted.sql')
Run 'fresh: resolve refused without journal' 4 @('resolve', 'dbo.LegacyQuoted') $csFresh | Out-Null
Run 'fresh: baseline refuses mismatch' 4 @('baseline') $csFresh | Out-Null
$lq2 = "$t2\02_Programmables\03_StoredProcedures\dbo.LegacyQuoted.sql"
$h = (Get-FileHash $lq2).Hash
Run 'fresh: pull --dry-run' 0 @('pull', '--dry-run') $csFresh | Out-Null
Assert 'fresh: dry run wrote nothing' ((Get-FileHash $lq2).Hash -eq $h)
Run 'fresh: pull (database is the source of truth)' 0 @('pull') $csFresh | Out-Null
Assert 'fresh: pull took the database version' ((Get-Content $lq2 -Raw) -match 'changed on fresh')
Run 'fresh: baseline' 0 @('baseline') $csFresh | Out-Null
$sqlFiles = (Get-ChildItem $t2 -Recurse -Filter *.sql | Where-Object { $_.FullName -notmatch '\\\.dbsync\\' }).Count
Assert 'fresh: one baselined row per script' ((Sql DbSyncTest_Fresh "SELECT COUNT(*) FROM dbsync.DeployJournal WHERE Action = 'baselined'") -eq "$sqlFiles")
Run 'fresh: baseline again refused' 4 @('baseline') $csFresh | Out-Null
Run 'fresh: baseline --force' 0 @('baseline', '--force') $csFresh | Out-Null
$o = Run 'fresh: deploy after baseline' 0 @('deploy') $csFresh
Assert 'fresh: nothing to deploy after baseline' ($o -match 'Nothing to deploy')
Run 'fresh: check clean after baseline' 0 @('check') $csFresh | Out-Null
$folder = $t

$results | Format-Table -AutoSize
"{0} of {1} passed" -f ($results | Where-Object Ok).Count, $results.Count
if (($results | Where-Object { -not $_.Ok }).Count -gt 0) { exit 1 }

