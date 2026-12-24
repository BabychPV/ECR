<#
.SYNOPSIS
  One permanent deploy of a main SHA to live EcrLandUi (or to a rehearsal copy EcrReh_*). Replaces the per-window
  bNN toolkits (b66-b68: bNNL-live-run.ps1 + bNNL-win.ps1 + bNNL-*.ps1): the same steps and guards, nothing to edit per SHA.

.DESCRIPTION
  Steps (stops at the first failure; -From / -To run a part):
    Guard Publish MigGen Pre Backup Stop WorkerStop Migrate Upgrade Grants WorkerSwitch Start Account Verify Post LiveSha Sweep Finish
  - Guard    : quiet time (no live action 02:00-02:45, 03:15-04:15 - checked again before every step from Backup on),
               -ConfirmLive = 'LIVE:EcrLandUi:<h9>', SHA on origin/main, live app/worker = LIVE-SHA, migration plan
               from git (pending / unknown), PI SQL Client endpoints, fallback build present. Read-only.
  - Publish  : API + web + worker into NEW folders app-<h9> / worker-<h9> (never overwrites) while live keeps running;
               ProductVersion must contain <h9> (the expect-hash check).
  - MigGen   : 0 pending -> nothing; else the EF idempotent script from the last applied migration, its ids = pending.
  - Pre/Post : row counters + calc capture; Post prints the pre->post calc diff.
  - Backup   : BACKUP ... COPY_ONLY, CHECKSUM + VERIFYONLY - always before Stop and Migrate.
  - Stop / WorkerStop : live API/web by PID only (pids file + port owner + command line); queue drained, EcrWorker stopped.
  - Migrate  : 0 pending -> verifies only (nothing executed); else the script x2 (sqlcmd -I -b), 2nd run = 0 output.
  - Upgrade  : tools/setup-dev-db.ps1 -Upgrade (Sql/*.sql + seed). Grants: generated block of 11-install-guide.md.
  - BackupStopped: after the stop, before the first migration; a failed backup starts the previous version again.
  - WorkerSwitch / Start : EcrWorker -> worker-<h9>; app-<h9> detached (Start-LiveDetached.ps1 + Start-LiveApp.ps1).
  - Account / Verify / Finish : temporary f13-<h9>-sa (random password, ACL file, disabled in Finish); read-only verify.
  - LiveSha  : prepends the line to LIVE-SHA. Sweep: first composition sweep after the start, read-only.
  -DryRun    : prints every step; runs only the read-only ones (Guard, migration plan, Stop checks); writes nothing.
  -Rollback  : back to the previous build of LIVE-SHA (app + worker) on the same database, no down-migration and no
               database restore. Refused when the database has a migration the previous build does not know.
               Run it with the scripts of the NEW SHA: older ones cannot start a self-contained (-Package) build.
  -RepairWorker : only EcrWorker is pointed to worker-<h9> and started, when this deploy's API already runs without it.
  A database restore is NEVER done by this script: only by the human's separate word, by hand.

.EXAMPLE
  pwsh -File tools\live\Deploy-Live.ps1 -Sha 1fb9a1589 -ConfirmLive 'LIVE:EcrLandUi:1fb9a1589' -DryRun
.EXAMPLE
  pwsh -File tools\live\Deploy-Live.ps1 -Sha 1fb9a1589 -ConfirmLive 'LIVE:EcrLandUi:1fb9a1589'          # elevated
.EXAMPLE
  pwsh -File tools\live\Deploy-Live.ps1 -Sha 1fb9a1589 -ConfirmLive 'LIVE:EcrLandUi:1fb9a1589' -Rollback
.EXAMPLE
  pwsh -File tools\live\Deploy-Live.ps1 -Target Copy -Database EcrReh_deploy -Port 5291 -Sha 1fb9a1589   # rehearsal
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Alias('ExpectHash')][string]$Sha,
    [string]$ConfirmLive = '',
    [ValidateSet('Live', 'Copy')][string]$Target = 'Live',
    [string]$Worktree = '',
    [string]$Database = '',
    [int]$Port = 0,
    [string]$From = 'Guard',
    [string]$To = 'Finish',
    [switch]$DryRun,
    [switch]$Rollback,
    [switch]$RepairWorker,    # only switch EcrWorker to this deploy's worker, after it failed to switch
    # The ecr-msi artifact of CI (the .msi with its .msi.sha256 beside it), already on this disk: Publish lays it out
    # instead of building. Nothing is downloaded here.
    [string]$Package = '',
    [string]$Repo = 'H:\ECR',
    [string]$Server = 'localhost',
    [string]$CopyRoot = 'C:\ecr-wt\deploy-copy',
    [string]$CopyBackupRoot = 'C:\EcrData\deploy-bak',
    [string]$GrantPrincipal = 'NT SERVICE\EcrWorker',
    [int]$DrainSec = 600,
    [int]$DowntimeBudgetSec = 1800,
    [switch]$UpgradeTwice,
    [switch]$NoSweepWait)
$ErrorActionPreference = 'Stop'
trap { Write-Host "FAILED: $($_.Exception.Message)"; exit 1 }   # refusals before the main try (target, ConfirmLive) - one plain line, exit 1
. (Join-Path $PSScriptRoot 'DeployLive-Lib.ps1')

# ---------- refusals first: no path, drive or process access before the live word and the principal are checked ----------
$h9 = Get-DeployShortSha $Sha
if ($Target -eq 'Live') {
    if ($Database -and $Database -cne 'EcrLandUi') { throw "REFUSED: Live works on EcrLandUi only (got '$Database')" }
    if ($Port -gt 0 -and $Port -ne 5094) { throw "REFUSED: Live works on port 5094 only (got $Port)" }
    Assert-DeployConfirm $Sha $ConfirmLive
    if ($GrantPrincipal -cne 'NT SERVICE\EcrWorker') { throw "REFUSED: Live grants go to NT SERVICE\EcrWorker only (got '$GrantPrincipal')" }
}

# ---------- environment (the elevated \ECR\LiveWindow task sees only these paths) ----------
$GitDir = 'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\Git\cmd'
$DotnetRoot = @(Get-DeployDotnetRootCandidates) |
    Where-Object { $_ -and (Test-Path (Join-Path $_ 'dotnet.exe')) } | Select-Object -First 1
if ($DotnetRoot) { $env:DOTNET_ROOT = $DotnetRoot; $env:ECR_DOTNET_EXE = Join-Path $DotnetRoot 'dotnet.exe' }
$env:PATH = "$DotnetRoot;$env:USERPROFILE\.dotnet\tools;$GitDir;" + $env:PATH
$Shell = 'powershell.exe'   # child scripts run in Windows PowerShell exactly like the b6x toolkits (setup-dev-db.ps1, Start-LiveDetached.ps1)

# ---------- target ----------
$LiveRoot = 'F:\ecr-backup\land-ui'; $StateDir = 'H:\ECR\.sync-local'
if ($Target -eq 'Live') {
    $out = "E:\EcrBackup\deploy-$h9"
    $W = [pscustomobject]@{ Target = 'Live'; Db = 'EcrLandUi'; Server = $Server; Port = 5094; WebPort = 6094; Out = $out; Sec = "$out\secrets"; BackupDir = $out
        AppsRoot = $LiveRoot; PidsFile = "$LiveRoot\land-ui.pids.json"; LiveShaFile = "$StateDir\LIVE-SHA"; ApiLogDir = "$env:ProgramData\ECR\logs"; KeyDir = ''
        SetupPort = $(if (Get-NetTCPConnection -State Listen -LocalPort 5194 -ErrorAction SilentlyContinue) { 5195 } else { 5194 }); QueueMode = 'Database' }
} else {
    if (-not $Database) { throw 'REFUSED: -Target Copy needs -Database EcrReh_<name>' }
    if ($Port -le 0) { $Port = 5291 }
    Assert-DeployCopyTarget $Database $Port
    $root = Join-Path $CopyRoot $Database; $out = Join-Path $root $h9
    $W = [pscustomobject]@{ Target = 'Copy'; Db = $Database; Server = $Server; Port = $Port; WebPort = 0; Out = $out; Sec = "$root\secrets"; BackupDir = (Join-Path $CopyBackupRoot $Database)
        AppsRoot = $root; PidsFile = "$root\pids.json"; LiveShaFile = "$root\LIVE-SHA"; ApiLogDir = "$root\logs"; KeyDir = "$root\keys"
        SetupPort = $(if ($Port -eq 5298) { 5299 } else { 5298 }); QueueMode = 'InProcess' }
}
$W | Add-Member Base "http://localhost:$($W.Port)"
$W | Add-Member AppDir (Join-Path $W.AppsRoot "app-$h9")
$W | Add-Member WorkerDir (Join-Path $W.AppsRoot "worker-$h9")
if (-not $Worktree) { $Worktree = "C:\ecr-wt\deploy-$h9" }
$script:workerFailed = ''
$script:full = ''; $script:plan = $null; $script:cur = $null; $script:downAt = $null; $script:t0 = Get-Date

# ---------- helpers ----------
function Log([string]$m) {
    $x = "$((Get-Date).ToString('MM-dd HH:mm:ss')) [$($W.Target)] $(if ($DryRun) { 'DRY ' })$m"
    if (-not $DryRun) { New-Item -ItemType Directory -Force $W.Out | Out-Null; Add-Content "$($W.Out)\deploy.log" $x -Encoding UTF8 }
    Write-Host $x
}
function Invoke-Git { $r = & git.exe -C $Repo @args 2>&1; if ($LASTEXITCODE) { throw "git $($args -join ' ') failed: $r" }; $r }
function Sql([string]$q) {
    $r = sqlcmd -S $W.Server -E -d $W.Db -h -1 -W -s '|' -I -b -Q "SET NOCOUNT ON; IF DB_NAME() <> N'$($W.Db)' THROW 50000,'wrong db',1; $q"
    if ($LASTEXITCODE -ne 0) { throw "sql failed: $q ($r)" }
    @($r | Where-Object { $_ -ne $null -and "$_".Trim() -ne '' } | ForEach-Object { "$_".Trim() })
}
function Test-PortListen([int[]]$Ports) { [bool](Get-NetTCPConnection -State Listen -LocalPort $Ports -ErrorAction SilentlyContinue) }
function Assert-AppOff { foreach ($p in @($W.Port, $W.WebPort) | Where-Object { $_ -gt 0 }) { if (Test-PortListen $p) { throw "something listens on $p" } } }
function ActiveJobs { [int](Sql (Get-DeployActiveJobsSql) | Select-Object -First 1) }   # deferred Queued rows (AvailableAt ahead) do not count
function Test-Elevated { ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }
function Get-Version([string]$f) { if (Test-Path $f) { (Get-Item $f).VersionInfo.ProductVersion } else { '' } }
function Invoke-Heavy([scriptblock]$Body) {
    $slot = 'H:\ECR\.sync-local\gates\slot.ps1'; $s = $null
    if (Test-Path $slot) { . $slot; $s = Enter-HeavySlot }
    try { $env:MSBUILDDISABLENODEREUSE = '1'; & $Body } finally { if ($s) { Exit-HeavySlot $s } }
}
function Get-TreeMigrations([string]$Commit) { Get-DeployMigrationNames @(Invoke-Git ls-tree --name-only $Commit -- 'src/Ecr.Infrastructure/Persistence/Migrations/') }
function Get-DbMigrations { @(Sql 'SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId') }
function Get-WorkerDir {
    $svc = Get-CimInstance Win32_Service -Filter "Name='EcrWorker'"; if (-not $svc) { throw 'REFUSED: no EcrWorker service' }
    Split-Path ($svc.PathName -replace '^"([^"]+)".*$', '$1' -replace '\s+--supervisor.*$', '')
}
function Get-LiveShaLines { if (Test-Path $W.LiveShaFile) { @(Get-Content $W.LiveShaFile -Encoding UTF8) } else { @() } }
function Get-Current {
    # the build that runs now: LIVE-SHA line 1 and the pids file must agree (Live); the copy may have none yet.
    $h = Get-DeployLiveHistory (Get-LiveShaLines)
    $pids = if (Test-Path $W.PidsFile) { Get-Content $W.PidsFile -Raw | ConvertFrom-Json } else { $null }
    if ($W.Target -eq 'Live') {
        if (-not $h.Current -or -not $pids) { throw "REFUSED: cannot read the current live build ($($W.LiveShaFile), $($W.PidsFile))" }
        $app = Join-Path $W.AppsRoot $h.Current.App
        if ($pids.app -ne $app -and $pids.app -ne $W.AppDir) { throw "REFUSED: LIVE-SHA says $($h.Current.App) but $($W.PidsFile) runs $($pids.app)" }
        $wd = if ($h.Current.Worker) { Join-Path $W.AppsRoot $h.Current.Worker } else { Get-WorkerDir }
        if ($wd -eq $W.WorkerDir) { throw "REFUSED: LIVE-SHA worker is this deploy's $($W.WorkerDir)" }
        return [pscustomobject]@{ Sha = $h.Current.Sha; App = $app; Worker = $wd; Pids = $pids; Previous = $h.Previous }
    }
    if (-not $h.Current) { return [pscustomobject]@{ Sha = ''; App = ''; Worker = ''; Pids = $pids; Previous = $null } }
    [pscustomobject]@{ Sha = $h.Current.Sha; App = (Join-Path $W.AppsRoot $h.Current.App); Worker = $(if ($h.Current.Worker) { Join-Path $W.AppsRoot $h.Current.Worker } else { '' }); Pids = $pids; Previous = $h.Previous }
}
function Assert-Worktree {
    if (-not (Test-Path $Worktree)) {
        if ($DryRun) { throw "worktree $Worktree missing (a real run creates it: git worktree add --detach)" }
        Log "creating worktree $Worktree at $($script:full)"; $null = Invoke-Git worktree add --detach $Worktree $script:full
    }
    $h = (& git.exe -C $Worktree rev-parse HEAD).Trim(); if ($h -ne $script:full) { throw "worktree $Worktree is at $h, not $($script:full)" }
    $d = & git.exe -C $Worktree status --porcelain --untracked-files=no; if ($d) { throw "worktree $Worktree is dirty" }
    # untracked files that change a build (review L4): the ProductVersion stamp alone would not show them
    $u = @(& git.exe -C $Worktree ls-files --others --exclude-standard | Where-Object { $_ -match '(^|/)(Directory\.(Build|Packages)\.(props|targets)|nuget\.config|global\.json)$|\.(props|targets)$' })
    if ($u.Count) { throw "worktree $Worktree has untracked build files: $($u -join ', ')" }
}
function Stop-App([string]$ExpectAppDir, [switch]$Check) {
    # by PID only: pids file + the port owner + the command line of the expected build; nothing else is killed
    if (-not (Test-Path $W.PidsFile)) { Log "stop: no pids file $($W.PidsFile) - nothing runs"; return }
    $pids = Get-Content $W.PidsFile -Raw | ConvertFrom-Json
    foreach ($x in @(@{ n = 'api'; id = [int]$pids.api; port = $W.Port }, @{ n = 'web'; id = [int]$pids.web; port = $W.WebPort })) {
        if ($x.id -le 0) { continue }
        $c = Get-CimInstance Win32_Process -Filter "ProcessId=$($x.id)"
        if (-not $c) { Log "stop: $($x.n) pid $($x.id) not running"; continue }
        if ($Check -and -not $c.CommandLine) { Log "stop check: $($x.n) pid $($x.id) command line unreadable unelevated (the elevated real run checks it against $ExpectAppDir)" }
        elseif ($c.CommandLine -notlike "*$ExpectAppDir\*") { throw "REFUSED: pid $($x.id) is not from $ExpectAppDir ($($c.CommandLine))" }
        if ($x.port -gt 0) { $own = @(Get-NetTCPConnection -State Listen -LocalPort $x.port -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique); if ($own -notcontains $x.id) { throw "REFUSED: pid $($x.id) does not own port $($x.port) (owners: $($own -join ','))" } }
        if ($Check) { Log "stop check: would stop $($x.n) pid $($x.id)"; continue }
        Stop-Process -Id $x.id -Force; Log "stopped $($x.n) pid $($x.id)"
    }
    if ($Check) { return }
    $t = Get-Date; while (((Get-Date) - $t).TotalSeconds -lt 30 -and (Test-PortListen (@($W.Port, $W.WebPort) | Where-Object { $_ -gt 0 }))) { Start-Sleep 1 }
    Assert-AppOff; Log "ports free at $((Get-Date).ToString('HH:mm:ss'))"
}
function Start-App([string]$AppDir, [string]$Hash, [switch]$WithoutWorker) {
    Close-StoppedRecord
    $exit = "$($W.Out)\start-live.exit"; $logs = "$($W.Out)\start"
    # one string for the WMI command line: no quotes inside (Windows PowerShell 5.1 mangles embedded quotes), so no spaces in paths
    $a = "-AppDir $AppDir -ExpectHash $Hash -Database $($W.Db) -Server $($W.Server) -ApiPort $($W.Port) -WebPort $($W.WebPort) -PidsFile $($W.PidsFile) -LogDir $logs -ExitFile $exit -QueueMode $($W.QueueMode)"
    if ($WithoutWorker -and $W.Target -eq 'Live') { $a += ' -WithoutWorker' }
    if ($W.Target -eq 'Copy') { $a += " -Copy -ApiLogDir $($W.ApiLogDir) -KeyDir $($W.KeyDir)" }
    if (@($AppDir, $W.PidsFile, $logs, $exit, $W.ApiLogDir, $W.KeyDir | Where-Object { "$_" -match '\s' }).Count) { throw "REFUSED: a path with a space cannot go through the detached start: $a" }
    New-Item -ItemType Directory -Force $logs, $W.ApiLogDir | Out-Null
    & $Shell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Start-LiveDetached.ps1') -StartScript (Join-Path $PSScriptRoot 'Start-LiveApp.ps1') -StartArguments $a -ExitFile $exit -ApiPort $W.Port -LogDirectory $W.ApiLogDir | ForEach-Object { Log "start: $_" }
    if ($LASTEXITCODE) { throw "start $AppDir failed (see $logs\start-live.txt)" }
    $code = try { (Invoke-WebRequest "$($W.Base)/health/ready" -UseBasicParsing -TimeoutSec 120).StatusCode } catch { 0 }
    if ($code -ne 200) { throw "health/ready $code after start" }
}
function Set-Worker([string]$Dir) {
    & sc.exe config EcrWorker binPath= "`"$Dir\Ecr.Worker.exe`" --supervisor" | Out-Null; if ($LASTEXITCODE) { throw "sc config binPath rc $LASTEXITCODE" }; Log "EcrWorker binPath -> $Dir"
    Start-Service EcrWorker; Start-Sleep 20; $s = Get-Service EcrWorker; if ($s.Status -ne 'Running') { throw "EcrWorker $($s.Status)" }
    $all = @(Get-CimInstance Win32_Process -Filter "Name='Ecr.Worker.exe'"); $sup = $all | Where-Object { $_.CommandLine -like '*--supervisor*' }; $kids = @($all | Where-Object { $_.CommandLine -like '*--child*' })
    Log "EcrWorker Running; supervisor pid $($sup.ProcessId) ($($sup.ExecutablePath)); children $($kids.Count)"; if ($kids.Count -lt 1) { throw 'no --child processes after 20 s' }
    $since = (Get-Date).AddSeconds(-40); $bad = @(Get-ChildItem "$env:ProgramData\ECR\logs\worker" -Filter *.log -ErrorAction SilentlyContinue | Where-Object LastWriteTime -ge $since | Select-String -Pattern 'ECR-SYS-5031|Login failed|permission was denied' | Select-Object -First 3)
    if ($bad.Count) { throw "worker log: $($bad[0].Line)" }
}
function Stop-Worker([switch]$NoDrain) {
    if (-not $NoDrain) {
        if (Test-PortListen $W.Port) { throw "API still listens on $($W.Port) - stop it first" }
        $t = Get-Date; $calm = 0; while ($calm -lt 3) { if ((ActiveJobs) -eq 0) { $calm++ } else { $calm = 0 }; if (((Get-Date) - $t).TotalSeconds -gt $DrainSec) { throw "queue not idle after $DrainSec s: $(ActiveJobs) active - worker left RUNNING, stop here" }; Start-Sleep 2 }
        Log "queue idle after $([int]((Get-Date)-$t).TotalSeconds) s"
    }
    if ((Get-Service EcrWorker).Status -ne 'Stopped') { Stop-Service EcrWorker }
    $t = Get-Date; while (@(Get-CimInstance Win32_Process -Filter "Name='Ecr.Worker.exe'").Count -and ((Get-Date) - $t).TotalSeconds -lt 60) { Start-Sleep 1 }
    $left = @(Get-CimInstance Win32_Process -Filter "Name='Ecr.Worker.exe'").Count; Log "EcrWorker $((Get-Service EcrWorker).Status); Ecr.Worker.exe left: $left"; if ($left) { throw 'worker processes still alive' }
}
function Save-Counters([string]$Tag) {
    $f = "$($W.Out)\counters-$Tag.txt"
    $a = Sql "SELECT s.name+'.'+t.name, SUM(p.row_count) FROM sys.dm_db_partition_stats p JOIN sys.tables t ON t.object_id=p.object_id JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE p.index_id IN (0,1) GROUP BY s.name,t.name ORDER BY 1"
    $c = Sql "SELECT 'KPI calc.FormulaError', COUNT(*) FROM calc.FormulaError UNION ALL SELECT 'KPI cells #N/A', COUNT(*) FROM doc.CellValue WHERE ValueString LIKE N'#N/A%' UNION ALL SELECT 'KPI issues Current', COUNT(*) FROM calc.CalculationIssue i JOIN calc.CalculationRun r ON r.Id=i.CalculationRunId WHERE r.Status='Current'"
    ($a + $c) | Set-Content $f -Encoding UTF8; $f
}
function Compare-Counters([string]$A, [string]$B) {
    $ha = @{}; foreach ($l in Get-Content $A) { $p = $l -split '\|'; if ($p.Count -ge 2) { $ha[$p[0]] = [long]$p[1] } }
    $hb = @{}; foreach ($l in Get-Content $B) { $p = $l -split '\|'; if ($p.Count -ge 2) { $hb[$p[0]] = [long]$p[1] } }
    $d = @(foreach ($k in ($ha.Keys + $hb.Keys | Sort-Object -Unique)) { $x = [long]$ha[$k]; $y = [long]$hb[$k]; if ($x -ne $y) { "{0} {1} -> {2} ({3:+#;-#})" -f $k, $x, $y, ($y - $x) } })
    Log "counters $(Split-Path $A -Leaf) -> $(Split-Path $B -Leaf): $($d.Count) rows changed"; $d | Select-Object -First 40 | ForEach-Object { Log "   $_" }; , $d
}
function Save-Calc([string]$Tag) {
    $q = @"
SELECT 'res', r.DocumentId, ISNULL(r.PeriodKey,0), COUNT(*), CHECKSUM_AGG(CHECKSUM(cr.OutputCode,cr.SourceRowKey,cr.Value,cr.UnitId,cr.Kind,cr.SubstanceEntryId)) FROM calc.CalculationRun r JOIN calc.CalculationResult cr ON cr.CalculationRunId=r.Id WHERE r.Status='Current' GROUP BY r.DocumentId,r.PeriodKey
UNION ALL SELECT 'iss', r.DocumentId, ISNULL(r.PeriodKey,0), COUNT(*), CHECKSUM_AGG(CHECKSUM(i.ErrorCode,i.Kind,i.RowKey,i.StepCode,i.AffectedCount,i.TableDefId)) FROM calc.CalculationRun r JOIN calc.CalculationIssue i ON i.CalculationRunId=r.Id WHERE r.Status='Current' GROUP BY r.DocumentId,r.PeriodKey
UNION ALL SELECT 'ferr', DocumentId, ISNULL(PeriodKey,0), COUNT(*), CHECKSUM_AGG(CHECKSUM(ErrorCode,Kind,RowKey,TableDefId,ColumnDefId,FormulaDefId)) FROM calc.FormulaError GROUP BY DocumentId,PeriodKey
UNION ALL SELECT 'cells', ti.DocumentId, ti.PeriodKey, COUNT(*), CHECKSUM_AGG(CHECKSUM(tr.RowKey,cv.ColumnDefId,cv.ValueNumeric,cv.ValueString,cv.IsEmpty,cv.ValueBool,cv.ValueDate)) FROM doc.TableInstance ti JOIN doc.TableRow tr ON tr.TableInstanceId=ti.Id AND tr.PeriodKey=ti.PeriodKey JOIN doc.CellValue cv ON cv.TableRowId=tr.Id AND cv.PeriodKey=tr.PeriodKey WHERE tr.IsDeleted=0 GROUP BY ti.DocumentId,ti.PeriodKey
ORDER BY 1,2,3
"@
    $f = "$($W.Out)\calc-$Tag.txt"; Sql $q | Set-Content $f -Encoding UTF8; $f
}
function New-Backup([string]$Suffix = '') {
    New-Item -ItemType Directory -Force $W.BackupDir | Out-Null
    $stem = "$($W.Db)-pre-$h9$Suffix"
    $bak = Join-Path $W.BackupDir "$stem.bak"; $n = 1; while (Test-Path $bak) { $n++; $bak = Join-Path $W.BackupDir "$stem-$n.bak" }
    $t = Get-Date
    sqlcmd -S $W.Server -E -b -Q "BACKUP DATABASE [$($W.Db)] TO DISK=N'$bak' WITH COPY_ONLY, CHECKSUM, COMPRESSION, STATS=100" | Out-Null; if ($LASTEXITCODE) { throw 'backup failed - STOP (nothing changed yet)' }
    sqlcmd -S $W.Server -E -b -Q "RESTORE VERIFYONLY FROM DISK=N'$bak' WITH CHECKSUM" | Out-Null; if ($LASTEXITCODE) { throw 'VERIFYONLY failed - STOP (nothing changed yet)' }
    [ordered]@{ sha = $script:full; file = $bak; sha256 = (Get-FileHash $bak -Algorithm SHA256).Hash; at = (Get-Date).ToString('s'); atUtc = $t.ToUniversalTime().ToString('s') } | ConvertTo-Json | Set-Content "$($W.Out)\backup.json" -Encoding UTF8
    Log "backup ok $bak $([math]::Round((Get-Item $bak).Length/1MB)) MB in $([int]((Get-Date)-$t).TotalSeconds) s (COPY_ONLY, CHECKSUM, VERIFYONLY ok; recorded in backup.json)"; $bak
}
# A committed migration = the previous build no longer knows the database.
function Test-MigrationsCommitted {
    [bool]($script:cur.Sha -and -not (Get-DeployRollbackPlan (Get-TreeMigrations $script:cur.Sha) (Get-DbMigrations)).Allowed)
}
# The only way on after a committed migration is forward: the restore point taken before it does not expire then.
function Get-BackupMaxAgeHours { if (Test-MigrationsCommitted) { 87600 } else { 6 } }
# The stopped-stand backup belongs to one stop: once the stand runs, people work and it no longer holds everything.
function Close-StoppedRecord {
    $f = "$($W.Out)\backup-stopped.json"
    if (-not (Test-Path $f)) { return }
    # A damaged or locked record must not keep the API down: it is set aside, and without it Migrate refuses.
    try {
        $r = Get-Content $f -Raw | ConvertFrom-Json
        if ($r.standStartedAt) { return }
        $r | Add-Member standStartedAt (Get-Date).ToString('s'); $r | ConvertTo-Json | Set-Content $f -Encoding UTF8
    }
    catch {
        Log "the stopped-stand record $f cannot be updated: $($_.Exception.Message) - set aside, the start goes on"
        try { Move-Item $f "$f.bad-$((Get-Date).ToString('HHmmss'))" } catch { Log "!!! $f could not be set aside: do NOT migrate on it, run -From BackupStopped" }
    }
}
# Nothing was changed yet: the worker first (the API normally starts only beside it), then the API and web whatever came
# of the worker - people must not stay without the stand because of it.
function Restore-PreviousVersion([string]$Why) {
    if (-not $script:cur.App) { throw $Why }
    Log "$Why - starting the previous version again"
    $failed = @()
    $noWorker = $false
    if ($W.Target -eq 'Live') {
        try { if ((Get-Service EcrWorker).Status -ne 'Running') { Start-Service EcrWorker } } catch { $failed += "worker: $($_.Exception.Message)" }
        $noWorker = (Get-Service EcrWorker -ErrorAction SilentlyContinue).Status -ne 'Running'    # a missing service never keeps the API down
        if ($noWorker -and -not $failed.Count) { $failed += 'worker: not Running' }
    }
    try { Start-App $script:cur.App $script:cur.Sha.Substring(0, 9) -WithoutWorker:$noWorker; $script:downAt = $null } catch { $failed += "API: $($_.Exception.Message)" }
    if ($failed.Count) { throw "$Why. The previous version did NOT fully start ($($failed -join '; ')). Nothing was changed: Deploy-Live.ps1 -Sha $h9 -ConfirmLive 'LIVE:EcrLandUi:$h9' -Rollback" }
    if ($W.Target -eq 'Live') { Remove-Item "$StateDir\WINDOW-ACTIVE" -ErrorAction SilentlyContinue }
    throw "$Why. Nothing was changed; the previous version runs again"
}
function Assert-BackupProof {
    # review H1: -From Stop / -From Migrate / ... without Backup in the same run = the verified backup of THIS deploy must exist
    $f = "$($W.Out)\backup.json"; $r = if (Test-Path $f) { Get-Content $f -Raw | ConvertFrom-Json } else { $null }
    $exists = [bool]($r -and (Test-Path $r.file)); $hash = if ($exists) { (Get-FileHash $r.file -Algorithm SHA256).Hash } else { '' }
    Assert-DeployBackupRecord $r $script:full $exists $hash (Get-Date) (Get-BackupMaxAgeHours)
    sqlcmd -S $W.Server -E -b -Q "RESTORE VERIFYONLY FROM DISK=N'$($r.file)' WITH CHECKSUM" | Out-Null; if ($LASTEXITCODE) { throw "REFUSED: VERIFYONLY of $($r.file) failed" }
    Log "backup proof: $($r.file) from $($r.at), sha256 matches, VERIFYONLY ok"
}
function Test-BackupIntact($Record) {
    if (-not $Record -or -not (Test-Path $Record.file) -or (Get-FileHash $Record.file -Algorithm SHA256).Hash -ne $Record.sha256) { return $false }
    sqlcmd -S $W.Server -E -b -Q "RESTORE VERIFYONLY FROM DISK=N'$($Record.file)' WITH CHECKSUM" | Out-Null
    -not $LASTEXITCODE
}
# Read only, printed when a rollback is refused: which backup, is it whole, and what people did since it was taken.
function Show-RestoreFacts {
    $f = "$($W.Out)\backup-stopped.json"; $stopped = Test-Path $f
    if (-not $stopped) { $f = "$($W.Out)\backup.json" }
    $r = if (Test-Path $f) { Get-Content $f -Raw | ConvertFrom-Json } else { $null }
    $counts = @()
    if ($r -and $r.atUtc) { try { $counts = @(Sql (Get-DeployChangesSql ([datetime]$r.atUtc) "f13-$h9-sa")) } catch { Log "restore facts: journals not read: $($_.Exception.Message)" } }
    Format-DeployRestoreReport $r $stopped (Test-BackupIntact $r) $counts | ForEach-Object { Log $_ }
}
function CredPath { Join-Path $W.Sec 'deploy-cred.tsv' }
function New-RandomPw { $rb = New-Object byte[] 18; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($rb); 'Aa1!' + ([Convert]::ToBase64String($rb) -replace '[+/=]', 'x') }
function New-PwHash([string]$pw) { $salt = New-Object byte[] 16; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($salt); $kdf = New-Object Security.Cryptography.Rfc2898DeriveBytes($pw, $salt, 200000, [Security.Cryptography.HashAlgorithmName]::SHA512); "1.200000.$([Convert]::ToBase64String($salt)).$([Convert]::ToBase64String($kdf.GetBytes(64)))" }
function Get-ErrLines([string]$Dir, [datetime]$Since) {
    $s = $Since.ToString('yyyy-MM-dd HH:mm:ss'); $errs = @()
    foreach ($f in Get-ChildItem $Dir -Filter 'ecr-*.log' -ErrorAction SilentlyContinue | Where-Object { $_.Name -ge "ecr-$($Since.ToString('yyyyMMdd'))" }) {
        $fs = [IO.File]::Open($f.FullName, 'Open', 'Read', 'ReadWrite'); $sr = New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8); $all = $sr.ReadToEnd(); $sr.Close()
        $errs += @($all -split "`n" | Where-Object { $_.Length -ge 19 -and $_.Substring(0, 19) -ge $s -and $_ -match '\[ERR\]' })
    }
    , $errs
}

# ---------- steps ----------
function Step-Guard([switch]$Resume, [switch]$Downtime) {
    # A stand that is already down is resumed at any hour; the quiet time protects a running one.
    if ($W.Target -eq 'Live' -and (-not $Resume -or (Test-PortListen $W.Port))) { Assert-DeployQuietTime (Get-Date) }
    $script:full = "$(Invoke-Git rev-parse --verify "$Sha^{commit}")".Trim()
    if (-not $script:full.StartsWith($h9)) { throw "REFUSED: $Sha resolves to $($script:full)" }
    $null = & git.exe -C $Repo merge-base --is-ancestor $script:full origin/main; if ($LASTEXITCODE) { throw "REFUSED: $($script:full) is not on origin/main (git fetch first?)" }
    # publishing ahead (-To MigGen) may run unelevated; the downtime steps need the elevated \ECR\LiveWindow task
    if ($W.Target -eq 'Live' -and $Downtime -and -not $DryRun -and -not (Test-Elevated)) { throw 'REFUSED: run ELEVATED (the \ECR\LiveWindow task): live API/web were started elevated; EcrWorker service control' }
    if (-not $DotnetRoot) { throw 'REFUSED: dotnet SDK not found (the elevated shell must find the user SDK - b67 lesson)' }
    $script:cur = Get-Current
    if ($W.Target -eq 'Live') {
        if (-not $Resume -and (Get-Service EcrWorker).Status -ne 'Running') { throw 'REFUSED: EcrWorker not Running before the deploy' }
        foreach ($f in "$($script:cur.App)\api\Ecr.Api.dll", "$($script:cur.App)\web\index.html", "$($script:cur.Worker)\Ecr.Worker.exe") { if (-not (Test-Path $f)) { throw "REFUSED: fallback target $f missing" } }
    }
    if ($script:cur.App -and $script:cur.App -eq $W.AppDir) { throw "REFUSED: $($W.AppDir) is already the running build" }
    Log "guard: current build $(if ($script:cur.Sha) { $script:cur.Sha.Substring(0, 9) } else { 'none' }) app $($script:cur.App) worker $($script:cur.Worker) (= fallback of this deploy)"
    $script:plan = Get-DeployMigrationPlan (Get-TreeMigrations $script:full) (Get-DbMigrations)
    Log "guard: migrations db $($script:plan.Db), sha $($script:plan.Tree), last $($script:plan.From), pending [$($script:plan.Pending -join ',')] -> Migrate = $($script:plan.Mode)"
    if ($script:cur.Sha) { $g = @(Invoke-Git diff --name-only $script:cur.Sha $script:full -- tests/Ecr.TestKit docs/build/11-install-guide.md); Log "guard: grants sources changed since the current build: $(if ($g.Count) { $g -join ',' } else { 'none (Grants re-asserts)' })" }
    # SRC-1 (#1137): PI SQL Client endpoints are checked before every connection; DSN= is refused unless allowed. Read-only, endpoint text never printed.
    $bad = @(Sql "SELECT Code FROM ext.DataSource WHERE IsActive=1 AND Transport=1 AND (Endpoint LIKE N'%DSN=%' OR Endpoint NOT LIKE N'%Driver={PI SQL Client}%')")
    if ($bad.Count) { throw "REFUSED: active PI SQL Client sources SRC-1 would refuse: $($bad -join ',')" }; Log 'guard: PI SQL Client endpoints ok (SRC-1)'
    foreach ($f in "$($W.AppDir)\api\Ecr.Api.dll", "$($W.WorkerDir)\Ecr.Worker.exe") { $v = Get-Version $f; if ($v -and $v -notlike "*$h9*") { throw "REFUSED: $f exists and is $v, not $h9 (never overwrite: remove that folder by hand)" } }
    $sf = "$($W.Out)\deploy-state.json"
    if ($Resume -and (Test-Path $sf)) { $script:pendingAtStart = @((Get-Content $sf -Raw | ConvertFrom-Json).pending) } else { $script:pendingAtStart = $script:plan.Pending }
    if (-not $DryRun) {
        New-Item -ItemType Directory -Force $W.Out | Out-Null
        if (-not ($Resume -and (Test-Path $sf))) { [ordered]@{ sha = $script:full; prevSha = $script:cur.Sha; prevApp = $script:cur.App; prevWorker = $script:cur.Worker; pending = $script:plan.Pending; started = (Get-Date).ToString('s') } | ConvertTo-Json | Set-Content $sf -Encoding UTF8 }
        if ($W.Target -eq 'Live' -and $Downtime) { "deploy $h9 by Deploy-Live.ps1 started $((Get-Date).ToString('s'))" | Set-Content "$StateDir\WINDOW-ACTIVE" -Encoding UTF8 }
    }
    Log "guard ok: sha $($script:full), worktree $Worktree, target $($W.Db):$($W.Port)"
}
function Step-Publish {
    # the FULL commit: a build of another commit with the same short prefix, or of a PR merge commit, is not this one
    $apiOk = (Get-Version "$($W.AppDir)\api\Ecr.Api.dll") -like "*+$($script:full)" -and (Test-Path "$($W.AppDir)\web\index.html")
    $wrkOk = (Get-Version "$($W.WorkerDir)\Ecr.Worker.exe") -like "*+$($script:full)"
    if ($apiOk -and $wrkOk) { Log "publish: $($W.AppDir) and $($W.WorkerDir) already published for $h9 - skip"; return }
    if ($Package) { if ($DryRun) { Log "publish: would lay out $Package -> $($W.AppDir) and $($W.WorkerDir)"; return }; Install-Package; return }
    if ($DryRun) { Log "publish: would build $Worktree -> $($W.AppDir) (api+web) and $($W.WorkerDir) (worker)"; return }
    Assert-Worktree
    Invoke-Heavy {
        Push-Location $Worktree
        try {
            if (-not $apiOk) {
                Push-Location src\Ecr.Web
                try {
                    if (-not (Test-Path node_modules)) { npm ci --no-audit --no-fund 2>&1 | Select-Object -Last 3 | ForEach-Object { Log "npm ci: $_" }; if ($LASTEXITCODE) { throw 'npm ci failed' } }
                    npm run build 2>&1 | Select-Object -Last 3 | ForEach-Object { Log "web: $_" }; if ($LASTEXITCODE) { throw 'npm run build failed' }
                } finally { Pop-Location }
            }
            dotnet restore Ecr.sln 2>&1 | Select-Object -Last 2 | ForEach-Object { Log "restore: $_" }; if ($LASTEXITCODE) { throw 'dotnet restore failed' }
            foreach ($x in @(@{ p = 'src\Ecr.Api\Ecr.Api.csproj'; d = $W.AppDir; sub = 'api'; ok = $apiOk }, @{ p = 'src\Ecr.Worker\Ecr.Worker.csproj'; d = $W.WorkerDir; sub = ''; ok = $wrkOk })) {
                if ($x.ok) { continue }
                $tmp = "$($x.d).tmp-$((Get-Date).ToString('HHmmss'))"; $dst = if ($x.sub) { Join-Path $tmp $x.sub } else { $tmp }
                dotnet publish $x.p -c Release -o $dst --no-restore 2>&1 | Select-Object -Last 2 | ForEach-Object { Log "publish: $_" }; if ($LASTEXITCODE) { throw "publish $($x.p) failed" }
                if ($x.sub) { Copy-Item src\Ecr.Web\dist (Join-Path $tmp 'web') -Recurse }
                if (Test-Path $x.d) { throw "REFUSED: $($x.d) appeared meanwhile (never overwrite)" }
                Rename-Item $tmp (Split-Path $x.d -Leaf)
            }
        } finally { Pop-Location }
    }
    $va = Get-Version "$($W.AppDir)\api\Ecr.Api.dll"; $vw = Get-Version "$($W.WorkerDir)\Ecr.Worker.exe"
    if ($va -notlike "*+$($script:full)" -or $vw -notlike "*+$($script:full)") { throw "ProductVersion api '$va' / worker '$vw' is not $($script:full)" }
    if (-not (Test-Path "$($W.AppDir)\web\index.html")) { throw 'web copy missing' }
    "$((Get-FileHash "$($W.AppDir)\api\Ecr.Api.dll").Hash)  Ecr.Api.dll  $va`r`n$((Get-FileHash "$($W.WorkerDir)\Ecr.Worker.dll").Hash)  Ecr.Worker.dll  $vw" | Set-Content "$($W.Out)\app-hash.txt"
    Log "published api+web $($W.AppDir) and worker $($W.WorkerDir): $va"
}
# -Package: the payload of the CI MSI (self-contained; api and worker in one folder, web in wwwroot) laid out as app-<h9>
# and worker-<h9>. Refused unless the MSI hash matches, every Ecr binary carries the FULL commit SHA and no key file is in it.
function Install-Package {
    if (-not (Test-Path $Package)) { throw "REFUSED: package $Package not found" }
    if (-not (Test-Path "$Package.sha256")) { throw "REFUSED: $Package.sha256 not found" }
    foreach ($d in $W.AppDir, $W.WorkerDir) { if (Test-Path $d) { throw "REFUSED: $d exists (never overwrite). If both app and worker folders are there, rerun without -Package; if only one, remove it by hand, else the other is built here" } }
    $expected = Get-Content "$Package.sha256" -TotalCount 1
    $actual = (Get-FileHash $Package -Algorithm SHA256).Hash
    Assert-DeployPackageHash $expected $actual $script:full    # before msiexec opens the file
    $unpack = Join-Path $W.Out "package-$((Get-Date).ToString('HHmmss'))"
    New-Item -ItemType Directory -Force $unpack | Out-Null
    # administrative install: files only, no services and no registration
    $msi = Start-Process msiexec.exe -ArgumentList "/a `"$((Resolve-Path $Package).Path)`" /qn TARGETDIR=`"$unpack`"" -Wait -PassThru
    if ($msi.ExitCode) { throw "msiexec /a rc $($msi.ExitCode)" }
    $found = @(Get-ChildItem $unpack -Recurse -File -Filter 'Ecr.Api.exe')
    if ($found.Count -ne 1) { throw "REFUSED: $($found.Count) Ecr.Api.exe in the package" }
    $root = $found[0].DirectoryName
    $files = @(Get-ChildItem $root -Recurse -File | ForEach-Object { $_.FullName.Substring($root.Length).TrimStart('\') })
    $versions = @{}
    foreach ($f in Get-ChildItem $root -File | Where-Object { $_.Name -match '^Ecr\..*\.(dll|exe)$' }) { $versions[$f.Name] = Get-Version $f.FullName }
    Assert-DeployPackage $expected $actual $script:full $files $versions
    $tmpApp = "$($W.AppDir).tmp-$((Get-Date).ToString('HHmmss'))"; $tmpWorker = "$($W.WorkerDir).tmp-$((Get-Date).ToString('HHmmss'))"
    Copy-Item $root (Join-Path $tmpApp 'api') -Recurse
    Move-Item (Join-Path $tmpApp 'api\wwwroot') (Join-Path $tmpApp 'web')
    Copy-Item $root $tmpWorker -Recurse
    Rename-Item $tmpApp (Split-Path $W.AppDir -Leaf)
    Rename-Item $tmpWorker (Split-Path $W.WorkerDir -Leaf)
    "$actual  $(Split-Path $Package -Leaf)  $($script:full)" | Set-Content "$($W.Out)\app-hash.txt"
    Remove-Item $unpack -Recurse -Force    # our own unpacked copy, made above
    Log "published from package $Package (sha256 $actual, built from $($script:full)) -> $($W.AppDir), $($W.WorkerDir)"
}
function MigScript { "$($W.Out)\migrate-idempotent.sql" }
function Test-MigScript([string]$sp) {
    $ids = @(Select-String -Path $sp -Pattern "MigrationId\] = N'(2\d+_\w+)'" -AllMatches | ForEach-Object { $_.Matches } | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    $c = Test-DeployMigScriptCovers $ids $script:plan.Pending (Get-TreeMigrations $script:full)
    if (-not $c.Ok) { throw "migration script $sp does not fit: pending not in it [$($c.Missing -join ',')], not of this SHA [$($c.Foreign -join ',')] - delete it and rerun -From MigGen" }
}
function Step-MigGen {
    if ($script:plan.Mode -eq 'verify') { Log 'MigGen: 0 pending migrations - nothing to generate'; return }
    $sp = MigScript
    if (Test-Path $sp) { Test-MigScript $sp; Log "MigGen: script present ($sp sha256 $((Get-FileHash $sp).Hash)) - reused"; return }
    if ($DryRun) { Log "MigGen: would generate the idempotent script from $($script:plan.From) for [$($script:plan.Pending -join ',')]"; return }
    Assert-Worktree
    Invoke-Heavy { Push-Location $Worktree; try { if (-not (Test-Path src\Ecr.Infrastructure\obj\project.assets.json)) { dotnet restore Ecr.sln 2>&1 | Select-Object -Last 1 | ForEach-Object { Log "restore: $_" }; if ($LASTEXITCODE) { throw 'dotnet restore failed' } }; dotnet ef migrations script $script:plan.From --idempotent --project src/Ecr.Infrastructure --startup-project src/Ecr.Infrastructure --output $sp 2>&1 | Select-Object -Last 3 | ForEach-Object { Log "ef: $_" }; if ($LASTEXITCODE) { throw 'dotnet ef migrations script failed' } } finally { Pop-Location } }
    Test-MigScript $sp; Log "MigGen: made here from $($script:full): $sp $([math]::Round((Get-Item $sp).Length/1KB)) KB sha256 $((Get-FileHash $sp).Hash)"
}
function Step-Counters([string]$Tag) {
    if ($DryRun) { Log "counters $($Tag): would save row counters + calc capture"; return }
    $f = Save-Counters $Tag; $c = Save-Calc $Tag; Log "counters $f ; calc $c $((Get-Content $c).Count) lines"
    if ($Tag -eq 'post') {
        $null = Compare-Counters "$($W.Out)\counters-pre.txt" "$($W.Out)\counters-post.txt"
        $x = @(Get-Content "$($W.Out)\calc-pre.txt"); $y = @(Get-Content "$($W.Out)\calc-post.txt"); $d = @(Compare-Object $x $y)
        Log "calc pre->post: lines $($x.Count)/$($y.Count) diffs $($d.Count)"; $d | Select-Object -First 12 | ForEach-Object { Log "   $($_.SideIndicator) $($_.InputObject)" }
    }
}
function Step-Backup { if ($DryRun) { Log "backup: would BACKUP [$($W.Db)] COPY_ONLY, CHECKSUM, COMPRESSION to $($W.BackupDir) + VERIFYONLY"; return }; $null = New-Backup }
function Test-StopConditions {
    $ram = [math]::Round((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB, 1)
    $builders = @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='MSBuild.exe' OR Name='testhost.exe'" |
        Where-Object { ($_.Name -ne 'dotnet.exe' -and $_.CommandLine -notmatch '/nodemode:') -or $_.CommandLine -match 'dotnet(\.exe)?"?\s+(build|test|publish|ef|msbuild)\b' } | ForEach-Object { "$($_.Name) pid $($_.ProcessId)" })
    $busy = 0   # the lock files of gates\slot.ps1: a held one cannot be opened
    foreach ($f in @(Get-ChildItem 'H:\ECR\.sync-local\gates\slots\*.lock' -ErrorAction SilentlyContinue)) {
        try { [IO.File]::Open($f.FullName, 'Open', 'ReadWrite', 'None').Dispose() } catch { $busy++ } }
    $disk = [ordered]@{}
    foreach ($p in $W.Out, $W.AppsRoot) { $root = [IO.Path]::GetPathRoot($p); $disk[$root] = [math]::Round((New-Object IO.DriveInfo $root).AvailableFreeSpace / 1GB, 1) }
    foreach ($r in @(Sql "SELECT CONCAT(v.volume_mount_point, N'|', v.available_bytes / 1048576) FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id, f.file_id) v WHERE f.database_id = DB_ID()")) {
        $mount, $mb = "$r" -split '\|'; if ($mb) { $disk["database volume $mount"] = [math]::Round([double]$mb / 1024, 1) } }
    Assert-DeployStopConditions $ram $builders $busy $disk
}
# After the stop only finished files are used: the published build and, with pending migrations, their checked script.
function Assert-ReadyToStop {
    # Only while the stand runs: a second pass (-From Pre after -To WorkerStop) must not be refused with it already down.
    if ($W.Target -eq 'Live' -and (Test-PortListen $W.Port)) { Test-StopConditions }
    # Start-App refuses a path with a space; here it is refused while the stand is still up.
    if (@($W.AppDir, $W.PidsFile, $W.Out, $W.ApiLogDir, $W.KeyDir | Where-Object { "$_" -match '\s' }).Count) { throw 'REFUSED: a path with a space cannot go through the detached start; the stand is not stopped' }
    Assert-Worktree
    if (-not (Select-String -Path (Join-Path $Worktree 'tools\setup-dev-db.ps1') -SimpleMatch '$PrebuiltApp' -Quiet)) { throw 'REFUSED: setup-dev-db.ps1 of this SHA has no -PrebuiltApp (it would compile while the stand is down); the stand is not stopped' }
    foreach ($f in "$($W.AppDir)\api\Ecr.Api.dll", "$($W.AppDir)\web\index.html", "$($W.WorkerDir)\Ecr.Worker.exe") { if (-not (Test-Path $f)) { throw "REFUSED: $f missing - run -From Publish; the stand is not stopped" } }
    foreach ($f in "$($W.AppDir)\api\Ecr.Api.dll", "$($W.WorkerDir)\Ecr.Worker.exe") { $v = Get-Version $f; if ($v -notlike "*+$($script:full)") { throw "REFUSED: $f is '$v', not built from $($script:full); the stand is not stopped" } }
    if ($script:plan.Mode -ne 'verify') {
        $sp = MigScript; if (-not (Test-Path $sp)) { throw "REFUSED: migration script $sp missing - run -From MigGen; the stand is not stopped" }
        Test-MigScript $sp
    }
}
function Step-Stop {
    $exp = if ($script:cur.App) { $script:cur.App } else { $W.AppDir }
    if ($DryRun) { Stop-App $exp -Check; return }
    Assert-ReadyToStop
    if (Test-PortListen $W.Port) { Close-StoppedRecord }    # it has been running, maybe started by hand
    $script:downAt = Get-Date; $script:stopAt = $script:downAt; Log 'downtime starts'; Stop-App $exp
}
function Step-WorkerStop {
    if ($W.Target -eq 'Copy') { Log "worker: copy has no EcrWorker service; queue active rows now $(ActiveJobs)"; return }
    if ($DryRun) { Log "worker: would drain the queue (now $(ActiveJobs) active) and stop EcrWorker"; return }
    try { Stop-Worker }
    catch { if (Test-MigrationsCommitted) { throw }; Restore-PreviousVersion "worker did not stop: $($_.Exception.Message)" }
}
function Confirm-WorkerStopped {
    # review H1: -From Migrate / -From Upgrade skip WorkerStop - the production queue must not take a job mid-migration
    if ($W.Target -ne 'Live') { return }
    if ((Get-Service EcrWorker).Status -ne 'Stopped') { Log 'worker: EcrWorker still running before a schema/seed step - draining and stopping it now'; Stop-Worker }
}
# The restore point: the database after the last person's change and before the first migration. A failed or unverified
# backup starts the previous version again - unless a migration is already committed, then the earlier restore point stays.
function Step-BackupStopped {
    if ($DryRun) { Log "backup with the stand stopped: would BACKUP [$($W.Db)] to $($W.BackupDir) + VERIFYONLY"; return }
    $kept = "$($W.Out)\backup-stopped.json"
    if (Test-MigrationsCommitted) {
        if (-not (Test-Path $kept)) { throw 'REFUSED: migrations are already committed and there is no backup taken with the stand stopped' }
        Log "backup with the stand stopped: migrations already committed, the earlier restore point is kept ($kept)"; return
    }
    Assert-AppOff; Confirm-WorkerStopped
    try {
        $null = New-Backup '-stopped'
        Copy-Item "$($W.Out)\backup.json" $kept    # replaces the record of an earlier stop only when the new backup is verified
    }
    catch { Restore-PreviousVersion "backup with the stand stopped failed: $($_.Exception.Message)" }
}
function Assert-StoppedBackup {
    $f = "$($W.Out)\backup-stopped.json"; $r = if (Test-Path $f) { Get-Content $f -Raw | ConvertFrom-Json } else { $null }
    if (-not $r) { throw 'REFUSED: no backup taken with the stand stopped - run -From BackupStopped' }
    if ($r.standStartedAt -and -not (Test-MigrationsCommitted)) { throw "REFUSED: the stand has run since that backup ($($r.standStartedAt)) - run -From BackupStopped" }
    $exists = Test-Path $r.file
    Assert-DeployBackupRecord $r $script:full $exists $(if ($exists) { (Get-FileHash $r.file -Algorithm SHA256).Hash } else { '' }) (Get-Date) (Get-BackupMaxAgeHours)
}
function Step-Migrate {
    $p = Get-DeployMigrationPlan (Get-TreeMigrations $script:full) (Get-DbMigrations)
    if ($p.Mode -eq 'verify') { Log "migrate: 0 pending (db $($p.Db), last $($p.From)) - verified, nothing executed"; return }
    if ($DryRun) { Log "migrate: would apply [$($p.Pending -join ',')] twice (2nd = 0 changes)"; return }
    Assert-AppOff; Confirm-WorkerStopped
    Assert-StoppedBackup
    $script:plan = $p; $sp = MigScript; if (-not (Test-Path $sp)) { throw "migration script $sp missing (step MigGen)" }; Test-MigScript $sp
    Assert-AppOff; $q = ActiveJobs; if ($q -ne 0) { if ($W.Target -eq 'Live') { throw "queue not empty ($q)" } else { Log "migrate: copy queue has $q stale rows (in-process queue; recovered at the next start)" } }
    foreach ($i in 1, 2) {
        $t = Get-Date; $o = "$($W.Out)\migrate-run$i.out"
        sqlcmd -S $W.Server -E -d $W.Db -I -b -f i:65001 -i $sp -o $o
        if ($LASTEXITCODE) { Get-Content $o | Select-Object -Last 8 | ForEach-Object { Log "   $_" }; throw "migration run $i failed rc $LASTEXITCODE (one transaction per migration; the committed ones stay recorded: rerun -From Migrate applies the rest with the same idempotent script). Roll back the app with -Rollback only if no migration was committed; otherwise a database restore = only by the human's word" }
        Log "migration run$i rc 0 $([int]((Get-Date)-$t).TotalSeconds) s, output $((Get-Item $o).Length) B"
    }
    $after = Get-DeployMigrationPlan (Get-TreeMigrations $script:full) (Get-DbMigrations)
    if ($after.Mode -ne 'verify') { throw "still pending after the script: $($after.Pending -join ',')" }
    if ((Get-Item "$($W.Out)\migrate-run2.out").Length -gt 0) { throw '2nd run produced output (expected 0 changes = idempotent)' }
    Log "migrate: applied $($p.Pending.Count), last $($after.From), 2nd run 0 changes"
}
function Invoke-Setup([int]$n) {
    Assert-AppOff; if (Test-PortListen $W.SetupPort) { throw "setup port $($W.SetupPort) busy" }
    # fx-recalc-queue-mode-fail-closed (MED-1): the seed start states its queue mode explicitly - Quartz, so this short
    # process never takes jobs from the database queue of the target (live itself is started with Database by Start-LiveApp).
    $env:ECR_Jobs__Queue__Mode = 'Quartz'
    # No Invoke-Heavy: it waits (up to 90 min) for a build slot and free memory, and nothing is built here - the stand is down.
    & { $t = Get-Date; Push-Location $Worktree; try { & $Shell -NoProfile -ExecutionPolicy Bypass -File tools\setup-dev-db.ps1 -Server $W.Server -Database $W.Db -Upgrade -PrebuiltApp "$($W.AppDir)\api" -AppPort $W.SetupPort -StartupTimeoutSec 300 2>&1 | Out-File "$($W.Out)\setup-upgrade-$n.txt" -Encoding utf8; $rc = $LASTEXITCODE } finally { Pop-Location }
        Log "setup -Upgrade #$n rc $rc $([int]((Get-Date)-$t).TotalSeconds) s"; if ($rc) { throw "setup -Upgrade failed (see $($W.Out)\setup-upgrade-$n.txt)" } }
    if (Test-PortListen $W.SetupPort) { throw 'setup left an app running' }
}
function Step-Upgrade {
    if ($DryRun) { Log "upgrade: would run tools\setup-dev-db.ps1 -Upgrade on $($W.Db) (seed; app port $($W.SetupPort))"; return }
    Assert-AppOff; Confirm-WorkerStopped
    Assert-Worktree; $null = Save-Counters 'before-upgrade1'; Invoke-Setup 1; $null = Save-Counters 'after-upgrade1'
    $null = Compare-Counters "$($W.Out)\counters-before-upgrade1.txt" "$($W.Out)\counters-after-upgrade1.txt"
    Log "queue after setup (the seed start takes no job, so no Running row of it is expected): $(ActiveJobs)"
    if ($UpgradeTwice -and $W.Target -eq 'Copy') {
        Invoke-Setup 2; $null = Save-Counters 'after-upgrade2'
        $d = @(Compare-Counters "$($W.Out)\counters-after-upgrade1.txt" "$($W.Out)\counters-after-upgrade2.txt")
        $real = @($d | Where-Object { $_ -notmatch '^(aud|itg)\.|SecurityEvent|JobProgress|Heartbeat|Health' }); if ($real.Count) { throw "second -Upgrade changed data: $($real -join ' ; ')" }
        Log 'upgrade #2: 0 data changes outside aud/itg (idempotent)'
    }
}
function Step-Grants {
    $md = Get-Content (Join-Path $Worktree 'docs\build\11-install-guide.md') -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
    if (-not $md) { if ($DryRun) { $md = (Invoke-Git show "$($script:full):docs/build/11-install-guide.md") -join "`n" } else { Assert-Worktree; $md = Get-Content (Join-Path $Worktree 'docs\build\11-install-guide.md') -Raw -Encoding UTF8 } }
    $stmts = Get-DeployGrantStatements $md $GrantPrincipal
    if (-not [int](Sql "SELECT CASE WHEN DATABASE_PRINCIPAL_ID(N'$GrantPrincipal') IS NULL THEN 0 ELSE 1 END" | Select-Object -First 1)) { throw "REFUSED: principal $GrantPrincipal missing in $($W.Db) - creating a principal is a rights change: stop, ask the coordinator" }
    $cnt = "SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'$GrantPrincipal')"
    $before = [int](Sql $cnt | Select-Object -First 1)
    if ($DryRun) { Log "grants: would re-assert $($stmts.Count) statements of 11-install-guide.md for $GrantPrincipal (now $before permission rows)"; return }
    $r = @(sqlcmd -S $W.Server -E -d $W.Db -h -1 -W -I -b -Q ("SET NOCOUNT ON; IF DB_NAME() <> N'$($W.Db)' THROW 50000,'wrong db',1;`r`n" + ($stmts -join "`r`n")) 2>&1); if ($LASTEXITCODE) { throw "grants failed: $($r -join ' ')" }
    $after = [int](Sql $cnt | Select-Object -First 1)
    Log "grants: $($stmts.Count) statements for $GrantPrincipal; permission rows $before -> $after$(if ($after -ne $before) { ' (NEW rights from this SHA - name them in the report)' } else { ' (re-asserted, nothing new)' })"
}
function Step-WorkerSwitch {
    if ($W.Target -eq 'Copy') { Log "worker: copy has no service; $($W.WorkerDir) is $(Get-Version "$($W.WorkerDir)\Ecr.Worker.exe")"; return }
    if ($DryRun) { Log "worker: would point EcrWorker to $($W.WorkerDir) and start it"; return }
    # A worker that does not switch or start must not keep people without the stand: the API runs without it (queue
    # Database, executor Worker), recalculation jobs wait in the database and are not lost. The run still ends as failed.
    try {
        if ((Get-Service EcrWorker).Status -ne 'Stopped') { throw 'EcrWorker is not Stopped' }
        $v = Get-Version "$($W.WorkerDir)\Ecr.Worker.exe"; if ($v -notlike "*$h9*") { throw "worker $($W.WorkerDir) is $v" }
        & icacls $W.WorkerDir /grant 'NT SERVICE\EcrWorker:(OI)(CI)RX' | Out-Null; if ($LASTEXITCODE) { throw "icacls rc $LASTEXITCODE" }
        Set-Worker $W.WorkerDir
    }
    catch {
        $why = $_.Exception.Message
        try { Stop-Worker -NoDrain } catch { $why = "$why; and it could not be stopped: $($_.Exception.Message)" }    # half started: jobs wait rather than fail
        $back = if (Test-MigrationsCommitted) { 'a migration is committed, so there is no way back by script' } else { "or go back: Deploy-Live.ps1 -Rollback -Sha $h9" }
        $script:workerFailed = "EcrWorker did NOT switch: $why. The new API is started without it: BACKGROUND JOBS (recalculation) DO NOT RUN, they wait in the database. Repair and run: Deploy-Live.ps1 -Sha $h9 -ConfirmLive 'LIVE:EcrLandUi:$h9' -RepairWorker; $back"
        Log "!!! $($script:workerFailed)"
    }
}
function Step-Start {
    if ($DryRun) { Log "start: would start $($W.AppDir) detached (Start-LiveDetached.ps1 + Start-LiveApp.ps1) on :$($W.Port)$(if ($W.WebPort) { " + web :$($W.WebPort)" }), queue $($W.QueueMode)"; return }
    Start-App $W.AppDir $h9 -WithoutWorker:([bool]$script:workerFailed)
    if ($script:downAt) { Log "downtime ends: $([int]((Get-Date) - $script:downAt).TotalSeconds) s"; $script:upAt = Get-Date; $script:downAt = $null }
}
function Step-Account {
    if ($DryRun) { Log "account: would create/enable temporary f13-$h9-sa (random password, ACL file; disabled in Finish)"; return }
    New-Item -ItemType Directory -Force $W.Sec | Out-Null
    $u = "f13-$h9-sa"; $pw = New-RandomPw; $h = New-PwHash $pw
    $q = "SET XACT_ABORT ON; BEGIN TRAN; IF NOT EXISTS (SELECT 1 FROM sec.[User] WHERE UserName=N'$u') INSERT sec.[User] (UserName,DisplayName,Provider,PasswordHash,SecurityStamp,FailedAttempts,MustChangePassword,IsBootstrapAdmin,IsActive,CreatedAt) VALUES (N'$u',N'deploy temporary (disabled at the end)',1,N'$h',CONVERT(nvarchar(64),NEWID()),0,0,0,1,SYSUTCDATETIME()); ELSE UPDATE sec.[User] SET PasswordHash=N'$h',IsActive=1,FailedAttempts=0,LockedUntil=NULL,MustChangePassword=0 WHERE UserName=N'$u'; DECLARE @u int=(SELECT Id FROM sec.[User] WHERE UserName=N'$u'); INSERT sec.RoleAssignment (RoleId,UserId) SELECT r.Id,@u FROM sec.Role r WHERE r.Code=N'SystemAdministrator' AND NOT EXISTS (SELECT 1 FROM sec.RoleAssignment x WHERE x.RoleId=r.Id AND x.UserId=@u); COMMIT; SELECT @u;"
    $script:accountDone = $true   # re-review R2: set before the commit; the catch also asks the database (R1)
    $id = Sql $q | Select-Object -Last 1
    $keep = @(if (Test-Path (CredPath)) { Get-Content (CredPath) | Where-Object { $_ -notlike "$u`t*" } })
    [IO.File]::WriteAllText((CredPath), ((($keep + "$u`t$pw") -join "`r`n") + "`r`n")); & icacls (CredPath) /inheritance:r /grant:r "$($env:USERNAME):F" | Out-Null
    if ($LASTEXITCODE) { throw "icacls on the credential file rc $LASTEXITCODE - the account is disabled by the failure handler" }
    $pw = $null; $h = $null; Log "account $u id $id (password in $(CredPath), ACL-restricted, never printed)"
}
function Step-Verify {
    if ($DryRun) { Log "verify: would check health, web, anonymous 401s, authenticated key GETs, issues/submission-target timings, [ERR] since start"; return }
    $since = if ($script:stopAt) { $script:stopAt.AddMinutes(-1) } else { (Get-Date).AddMinutes(-15) }
    . (Join-Path $Worktree 'tools\land\EcrApi.ps1'); Set-StrictMode -Off
    $tsv = "$($W.Out)\verify.tsv"; $fails = New-Object Collections.Generic.List[string]
    function Note([string]$x) { Add-Content $tsv $x -Encoding UTF8; Log "verify: $x" }
    function Anon([string]$u) { $t = Get-Date; $c = try { (Invoke-WebRequest "$($W.Base)$u" -UseBasicParsing -TimeoutSec 60).StatusCode } catch { [int]$_.Exception.Response.StatusCode }; [pscustomobject]@{ Status = $c; Ms = [int]((Get-Date) - $t).TotalMilliseconds } }
    function Api([string]$m, [string]$u) { $t = Get-Date; $r = Invoke-Ecr $m $u; [pscustomobject]@{ Status = $r.Status; Ms = [int]((Get-Date) - $t).TotalMilliseconds; Json = $r.Json; Code = (Get-EcrErrorCode $r) } }
    function Chk([string]$act, $r, [int]$exp) { $ok = $r.Status -eq $exp; Note "$act | $($r.Status) $($r.Code) | $($r.Ms)ms | exp $exp | $(if ($ok) { 'OK' } else { 'WRONG' })"; if (-not $ok) { $fails.Add("$act -> $($r.Status)") } }
    foreach ($h in '/health/live', '/health/ready') { Chk "GET $h" (Anon $h) 200 }
    if ($W.WebPort -gt 0) { $wc = try { (Invoke-WebRequest "http://localhost:$($W.WebPort)/" -UseBasicParsing -TimeoutSec 30).StatusCode } catch { 0 }; Note "web :$($W.WebPort) -> $wc"; if ($wc -ne 200) { $fails.Add("web $wc") } } else { Note 'web: copy serves no web' }
    Set-EcrStandConfirmation -Stand "localhost:$($W.Port)/$($W.Db)" -Url $W.Base -Database $W.Db
    $line = Get-Content (CredPath) | Where-Object { $_ -like "f13-$h9-sa`t*" } | Select-Object -Last 1; if (-not $line) { throw "no credential f13-$h9-sa (step Account)" }
    $ss = New-Object Security.SecureString; foreach ($ch in ($line -split "`t", 2)[1].ToCharArray()) { $ss.AppendChar($ch) }
    $null = Connect-Ecr -BaseUrl $W.Base -User "f13-$h9-sa" -Password $ss; $ss = $null; $line = $null
    # documents / periods / sheets come from the API of this stand (active projects), not from literals
    $plan = Get-DeployVerifyPlan { param($p) (Invoke-Ecr GET $p).Json }
    $keys = Get-DeployVerifyKeys $plan
    Note "plan: projects $(@($plan.Projects | ForEach-Object { $_.Id }) -join ',') documents $(@($plan.Documents).Count) period $($plan.PeriodKey) year-period $($plan.YearPeriodKey) sheets $(@($plan.SheetDefIds).Count)"
    foreach ($u in $keys) { Chk "anon GET $u" (Anon $u) 401 }
    foreach ($u in $keys) { Chk "GET $u" (Api GET $u) 200 }
    $cs = Api GET '/api/v1/calc-subjects'; $ids = @($cs.Json | ForEach-Object { if ($_.items) { $_.items } else { $_ } } | ForEach-Object { $_.id } | Where-Object { $_ })
    foreach ($id in $ids) { $noStream = $false; foreach ($s in 'stream', 'pipeline', 'periods', 'sync-state') { $r = Api GET "/api/v1/calc-subjects/$id/$s"; if ($s -eq 'stream' -and $r.Status -eq 404) { $noStream = $true }; $ok = $r.Status -eq 200 -or ($r.Status -eq 404 -and $noStream -and $s -ne 'periods'); Note "GET calc-subjects/$id/$s | $($r.Status) | $($r.Ms)ms | $(if ($ok) { 'OK' } else { 'WRONG' })"; if (-not $ok) { $fails.Add("calc-subjects/$id/$s -> $($r.Status)") } } }
    if ($plan.IssuesDocumentId) {
        $dd = $plan.IssuesDocumentId
        $ms = @(foreach ($i in 0..5) { $r = Api GET "/api/v1/documents/$dd/calculation-issues?periodKey=$($plan.YearPeriodKey)&year=true"; if ($r.Status -ne 200) { $fails.Add("issues year doc$dd -> $($r.Status)") }; $r.Ms }); Note "issues year doc$dd $($plan.YearPeriodKey): cold $($ms[0]) ms; warm $($ms[1..5] -join ',') ms"
        $t = Get-Date; $st = @(foreach ($s in $plan.SheetDefIds) { $r = Api GET "/api/v1/documents/$dd/submission-target?sheetDefId=$s&periodKey=$($plan.YearPeriodKey)"; if ($r.Status -ne 200) { $fails.Add("submission-target sheet $s -> $($r.Status)") }; $r.Ms }); Note "submission-target doc$dd x$(@($plan.SheetDefIds).Count): total $([int]((Get-Date)-$t).TotalMilliseconds) ms"
    } else { Note 'plan: no document in the active projects - issues/submission-target not probed' }
    $errs = Get-ErrLines $W.ApiLogDir $since; $errs | Select-Object -First 5 | ForEach-Object { Log "   ERR: $($_.Substring(0, [Math]::Min(300, $_.Length)))" }; Note "[ERR] in logs since $($since.ToString('HH:mm:ss')): $($errs.Count)"; if ($errs.Count) { $fails.Add("[ERR] $($errs.Count)") }
    Note "verify wrong=$($fails.Count) at $([int]((Get-Date) - $script:t0).TotalSeconds) s from the start"
    if ($fails.Count) { throw "verify wrong=$($fails.Count): $($fails -join ' ; ')" }
}
function Step-LiveSha {
    $pids = if (Test-Path $W.PidsFile) { Get-Content $W.PidsFile -Raw | ConvertFrom-Json } else { $null }
    $np = @($script:pendingAtStart).Count
    $note = "$np migrations$(if ($np) { ' idempotent x2' }); seed upgrade; $(if ($script:workerFailed) { 'WORKER NOT RUNNING; ' })worker-$h9$(if ($W.Target -eq 'Live') { ' EcrWorker; queue Database' }); Deploy-Live.ps1; see $($W.Out)\deploy.log"
    $line = New-DeployLiveShaLine $script:full (Get-Date) "app-$h9" $(if ($pids) { [int]$pids.api } else { 0 }) $note
    if ($DryRun) { Log "would prepend to $($W.LiveShaFile): $line"; return }
    $old = if (Test-Path $W.LiveShaFile) { Get-Content $W.LiveShaFile -Raw -Encoding UTF8 } else { '' }
    [IO.File]::WriteAllText($W.LiveShaFile, "$line`r`n$old", (New-Object Text.UTF8Encoding($false))); Log "LIVE-SHA: $line"
}
function Step-Sweep {
    $since = if ($script:stopAt) { $script:stopAt } else { (Get-Date).AddMinutes(-30) }
    if ($DryRun) { Log 'sweep: would wait for the first composition sweep (xx:02/xx:12 + 3 min) and count calcSubject runs, recalcs, SG changed-after-approval (read-only; needs the schema of the new SHA)'; return }
    if (-not $NoSweepWait) {
        $n = Get-Date; $next = @(foreach ($h in 0, 1) { foreach ($mm in 2, 12) { $n.Date.AddHours($n.Hour + $h).AddMinutes($mm) } }) | Where-Object { $_ -gt $since.AddSeconds(30) -and $_ -gt $n.AddSeconds(-180) } | Sort-Object | Select-Object -First 1
        if (-not $next) { $next = $n }; $until = $next.AddSeconds(180)
        # review M2: never wait into 02:00-02:45 / 03:15-04:15 (Finish follows and must not start there): count now instead
        if ($W.Target -eq 'Live' -and -not (Test-DeployDowntimeFits $n ([int]($until - $n).TotalSeconds + 120))) { Log "sweep: waiting until $($until.ToString('HH:mm')) would reach a quiet window - counting now without waiting"; $until = $n }
        Log "sweep: first composition sweep slot $($next.ToString('HH:mm')); counting at $($until.ToString('HH:mm:ss'))"
        while ((Get-Date) -lt $until) { Start-Sleep 10 }
    }
    $s = $since.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss')
    Sql "SELECT JobCode, State, COUNT(*) FROM itg.JobProgress WHERE CreatedAt >= '$s' AND (JobCode LIKE '%CalcSubject%' OR JobCode LIKE '%Compos%' OR JobCode LIKE '%Recalc%') GROUP BY JobCode, State ORDER BY 1,2" | ForEach-Object { Log "sweep: job $_" }
    $q = [int](Sql "SELECT COUNT(*) FROM itg.JobProgress WHERE CreatedAt >= '$s' AND JobCode LIKE '%CalcSubjectRunJob%'" | Select-Object -First 1)
    # fx-sweep-count-human-edits: recalcs after edits by people (tester drafts) are counted apart and do not raise the flag.
    $r, $rh, $hd = @((Sql (Get-DeploySweepRecalcSql $s) | Select-Object -First 1) -split '\|' | ForEach-Object { [int]$_ })
    $sg = Sql "SELECT COUNT(DISTINCT CONCAT(i.CalcSubjectId,'/',i.PeriodKey)), COUNT(*) FROM calc.CalculationIssue i JOIN calc.CalcSubject s ON s.Id=i.CalcSubjectId WHERE i.Kind=N'SourceChangedAfterApproval' AND s.Code LIKE N'%[_]SG' AND i.DetectedAt >= '$s'" | Select-Object -First 1
    $act = Sql "SELECT CONCAT('queued=',(SELECT COUNT(*) FROM itg.JobProgress WHERE State='Queued'),' running=',(SELECT COUNT(*) FROM itg.JobProgress WHERE State='Running'),' failed since start=',(SELECT COUNT(*) FROM itg.JobProgress WHERE State='Failed' AND CreatedAt >= '$s'))" | Select-Object -First 1
    $verdict = Get-DeploySweepVerdict -CalcSubjectRuns $q -SystemRecalcs $r -HumanRecalcs $rh -HumanDocuments $hd
    Log "sweep: $($verdict.Message); SG changed-after-approval (periods|issues) $sg, queue $act"
}
# re-review R1: whether the temporary account is active is asked from the database, not from an in-process flag,
# so a resumed run (-From Verify/Post/LiveSha/Sweep) that fails also disables it
function Test-TempAccountActive {
    $n = Sql "SET NOCOUNT ON; SELECT COUNT(*) FROM sec.[User] WHERE IsActive=1 AND UserName=N'f13-$h9-sa'" | Select-Object -Last 1
    [int]([string]$n).Trim() -gt 0
}
function Step-Finish {
    if ($DryRun) { Log 'finish: would disable temporary accounts and remove the credential file'; return }
    $n = Sql "UPDATE sec.[User] SET IsActive=0, SecurityStamp=CONVERT(nvarchar(64),NEWID()) WHERE IsActive=1 AND (UserName LIKE N'f13-$h9-%' OR (UserName LIKE N'f13-%' AND (DisplayName LIKE N'%temporary (disabled at the end)%'))); SELECT @@ROWCOUNT" | Select-Object -Last 1
    $script:finishDone = $true; Log "temporary accounts disabled: $n"; Remove-Item (CredPath) -Force -ErrorAction SilentlyContinue; Log 'credential file removed'
    if ($W.Target -eq 'Live') { Remove-Item "$StateDir\WINDOW-ACTIVE" -ErrorAction SilentlyContinue; Log 'WINDOW-ACTIVE removed' }
}

# ---------- rollback ----------
function Invoke-Rollback {
    # Back to the build that ran before this deploy, on the SAME database: app (+ web) and worker only.
    #  - the deploy finished (LIVE-SHA line 1 = -Sha)      -> target = the previous build of LIVE-SHA;
    #  - the deploy stopped half-way (deploy-state.json)   -> target = LIVE-SHA line 1 (the build before it).
    # Refused when the database has a migration the target does not know: that needs a database restore, which this
    # script never does (only by the human's separate word, by hand).
    if ($W.Target -eq 'Live' -and (Test-PortListen $W.Port)) { Assert-DeployQuietTime (Get-Date); Assert-DeployDowntimeFits (Get-Date) 300 'the rollback' }
    if ($W.Target -eq 'Live' -and -not $DryRun -and -not (Test-Elevated)) { throw 'REFUSED: run ELEVATED (the \ECR\LiveWindow task)' }
    $script:full = "$(Invoke-Git rev-parse --verify "$Sha^{commit}")".Trim()
    $h = Get-DeployLiveHistory (Get-LiveShaLines)
    if (-not $h.Current) { throw "REFUSED: $($W.LiveShaFile) has no build line" }
    if ($h.Current.Sha -eq $script:full) { $target = $h.Previous; $how = 'finished deploy' }
    elseif (Test-Path "$($W.Out)\deploy-state.json") { $target = $h.Current; $how = 'unfinished deploy' }
    else { throw "REFUSED: $h9 is neither LIVE-SHA line 1 nor a started deploy ($($W.Out)\deploy-state.json)" }
    if (-not $target) { throw 'REFUSED: LIVE-SHA has no previous build' }
    $p9 = $target.Sha.Substring(0, 9); $prevApp = Join-Path $W.AppsRoot $target.App
    $prevWorker = if ($target.Worker -and (Test-Path (Join-Path $W.AppsRoot $target.Worker))) { Join-Path $W.AppsRoot $target.Worker } else { '' }
    $va = Get-Version "$prevApp\api\Ecr.Api.dll"; if ($va -notlike "*$p9*") { throw "REFUSED: previous app $prevApp is '$va', not $p9" }
    if ($W.Target -eq 'Live') {
        if (-not (Test-Path "$prevApp\web\index.html")) { throw "REFUSED: $prevApp\web missing" }
        if ((Get-Version "$prevWorker\Ecr.Worker.exe") -notlike "*$p9*") { throw "REFUSED: previous worker '$prevWorker' missing or not $p9" }
    }
    $rb = Get-DeployRollbackPlan (Get-TreeMigrations $target.Sha) (Get-DbMigrations)
    if (-not $rb.Allowed) { try { Show-RestoreFacts } catch { Log "restore facts not available: $($_.Exception.Message)" } }
    if (-not $rb.Allowed) { Log "no way back by script; the way on is forward: $(if (Test-DeployFinished) { 'a new deploy of a fixed commit (this one is finished, -From is refused)' } else { "Deploy-Live.ps1 -Sha $h9 -ConfirmLive 'LIVE:EcrLandUi:$h9' -From Migrate" })" }
    if (-not $rb.Allowed) { throw $rb.Reason }
    $pids = if (Test-Path $W.PidsFile) { Get-Content $W.PidsFile -Raw | ConvertFrom-Json } else { $null }
    $running = if ($pids -and (Test-PortListen $W.Port)) { [string]$pids.app } else { '' }
    Log "rollback ($how): $h9 -> $p9 app $prevApp worker $(if ($prevWorker) { $prevWorker } else { 'n/a (copy)' }); running now: $(if ($running) { $running } else { 'nothing' }); $($rb.Reason)"
    if ($DryRun) { if ($running -and $running -ne $prevApp) { Stop-App $running -Check }; Log 'rollback: dry run - nothing stopped or started'; return }
    $t = Get-Date
    if ($running -and $running -ne $prevApp) { Stop-App $running }
    $workerFailed = ''
    if ($W.Target -eq 'Live') {
        try { if ((Get-WorkerDir) -ne $prevWorker -or (Get-Service EcrWorker).Status -ne 'Running') { Stop-Worker -NoDrain; Set-Worker $prevWorker } }
        catch { $workerFailed = $_.Exception.Message; Log "WORKER FAILED, the API is started anyway: $workerFailed" }
    }
    # "Already runs" means people can use it: a listening but unready API, or no web, is started again.
    if ($running -eq $prevApp -and (Test-StandUp)) { Log 'rollback: the previous app already runs' }
    else {
        if ($pids -and ($running -eq $prevApp -or (-not $running -and $W.WebPort -and (Test-PortListen $W.WebPort)))) { Stop-App ([string]$pids.app) }
        Start-App $prevApp $p9 -WithoutWorker:([bool]$workerFailed)
    }
    $sec = [int]((Get-Date) - $t).TotalSeconds
    $pids = Get-Content $W.PidsFile -Raw | ConvertFrom-Json
    $line = New-DeployLiveShaLine $target.Sha (Get-Date) $target.App ([int]$pids.api) "ROLLBACK from $h9 in $sec s; no migration, no restore; $(if ($prevWorker) { Split-Path $prevWorker -Leaf } else { 'no worker service' }); Deploy-Live.ps1 -Rollback"
    $old = Get-Content $W.LiveShaFile -Raw -Encoding UTF8; [IO.File]::WriteAllText($W.LiveShaFile, "$line`r`n$old", (New-Object Text.UTF8Encoding($false)))
    if ($W.Target -eq 'Live') { Remove-Item "$StateDir\WINDOW-ACTIVE" -ErrorAction SilentlyContinue }
    Log "ROLLBACK done in $sec s (stop -> health ready): $line"
    if ($workerFailed) { throw "the previous API runs, but EcrWorker did NOT start: $workerFailed - background jobs are not processed. Repair the service and run the same -Rollback again" }
}

# The worker did not switch and the run went on without it: the whole guard would refuse a second run over a finished
# deploy, so this way only asks that this deploy's API is the one that runs. The stand stays up.
function Invoke-RepairWorker {
    if ($W.Target -ne 'Live') { throw 'REFUSED: -RepairWorker is for Live (a copy has no EcrWorker service)' }
    if (-not $DryRun -and -not (Test-Elevated)) { throw 'REFUSED: run ELEVATED (the \ECR\LiveWindow task)' }
    $pids = if (Test-Path $W.PidsFile) { Get-Content $W.PidsFile -Raw | ConvertFrom-Json } else { $null }
    if (-not $pids -or $pids.app -ne $W.AppDir) { throw "REFUSED: the running build is not $($W.AppDir): the worker of another build must not be switched in" }
    $v = Get-Version "$($W.WorkerDir)\Ecr.Worker.exe"; if ($v -notlike "*$h9*") { throw "REFUSED: worker $($W.WorkerDir) is '$v', not $h9" }
    if ($DryRun) { Log "repair worker: would point EcrWorker to $($W.WorkerDir) and start it"; return }
    Stop-Worker -NoDrain
    & icacls $W.WorkerDir /grant 'NT SERVICE\EcrWorker:(OI)(CI)RX' | Out-Null; if ($LASTEXITCODE) { throw "icacls rc $LASTEXITCODE" }
    Set-Worker $W.WorkerDir
    Log "repair worker: EcrWorker runs $($W.WorkerDir); background jobs are processed again"
}
# Asked of the port, not of this run's memory: a failed rollback or a resumed run stopped nothing itself.
function Test-StandUp {
    # people come through the web port, and an API that listens may still be unready (a copy has no web)
    if (-not (Test-PortListen $W.Port) -or ($W.WebPort -and -not (Test-PortListen $W.WebPort))) { return $false }
    try { (Invoke-WebRequest "$($W.Base)/health/ready" -UseBasicParsing -TimeoutSec 30).StatusCode -eq 200 } catch { $false }
}
# A deploy written into LIVE-SHA cannot be resumed with -From.
function Test-DeployFinished { try { (Get-DeployLiveHistory (Get-LiveShaLines)).Current.Sha -like "$h9*" } catch { $false } }
function Write-DownNotice {
    if ($DryRun -or -not $W -or $W.Target -ne 'Live' -or (Test-StandUp)) { return }
    $since = if ($script:downAt) { " since $($script:downAt.ToString('HH:mm:ss'))" } else { '' }
    $confirm = "-Sha $h9 -ConfirmLive 'LIVE:EcrLandUi:$h9'"
    $next = if (Test-DeployFinished) { "This deploy is written as finished (-From is refused): go back with Deploy-Live.ps1 $confirm -Rollback, or forward with a new deploy of a fixed commit" }
            elseif ($script:workerFailed) { "Go on: Deploy-Live.ps1 $confirm -From WorkerSwitch (-From Start is refused while EcrWorker does not run). Or go back: the same with -Rollback" }
            else { "Go on: Deploy-Live.ps1 $confirm -From <the failed or next step>. Or go back: the same with -Rollback" }
    Log "live is DOWN$since (the API is not ready or the web port is closed). $next (-Rollback is refused once a migration is committed: then only forward). A database restore = only by the human's separate word."
}
function Assert-StepTime([string]$Step) {
    # Live time policy (review M1): steps that START the downtime (Backup, Stop) need now + the downtime budget outside
    # 02:00-02:45 / 03:15-04:15; once live is stopped the steps up to Start are never refused by the clock (that would
    # leave live down and half-updated); Account..Finish touch live only lightly and are not refused either.
    if ($W.Target -ne 'Live') { return }
    if ($Step -in @('Backup', 'Stop') -and -not (Test-PortListen $W.Port)) { return }    # already down: getting it up comes first
    if ($Step -in @('Backup', 'Stop')) { Assert-DeployQuietTime (Get-Date); Assert-DeployDowntimeFits (Get-Date) $DowntimeBudgetSec "step $Step" }
    elseif (-not (Test-DeployQuietTime (Get-Date))) { Log "WARN: step $Step inside a quiet window - allowed only because live is already in the deploy (downtime started before it)" }
}
# ---------- main ----------
try {
    if ($Rollback) { Invoke-Rollback; Write-DownNotice; Log "rollback OK in $([int]((Get-Date) - $script:t0).TotalSeconds) s"; exit 0 }
    if ($RepairWorker) { Invoke-RepairWorker; exit 0 }
    $steps = Get-DeployStepRange $From $To
    $downtime = [array]::IndexOf((Get-DeploySteps), $To) -ge [array]::IndexOf((Get-DeploySteps), 'Stop')
    $resume = $steps[0] -ne 'Guard'
    if ($resume) { Step-Guard -Resume -Downtime:$downtime }   # every partial run re-checks the guard first (read-only)
    if (Test-DeployNeedsBackupProof $steps) { Assert-BackupProof }   # review H1: no downtime step without the verified backup of this deploy
    foreach ($s in $steps) {
        Assert-StepTime $s
        $t = Get-Date; Log "-> $s"
        switch ($s) {
            'Guard' { Step-Guard -Downtime:$downtime } 'Publish' { Step-Publish } 'MigGen' { Step-MigGen } 'Pre' { Step-Counters 'pre' } 'Backup' { Step-Backup }
            'Stop' { Step-Stop } 'WorkerStop' { Step-WorkerStop } 'BackupStopped' { Step-BackupStopped } 'Migrate' { Step-Migrate } 'Upgrade' { Step-Upgrade } 'Grants' { Step-Grants }
            'WorkerSwitch' { Step-WorkerSwitch } 'Start' { Step-Start } 'Account' { Step-Account } 'Verify' { Step-Verify } 'Post' { Step-Counters 'post' }
            'LiveSha' { Step-LiveSha } 'Sweep' { Step-Sweep } 'Finish' { Step-Finish }
        }
        $sec = [int]((Get-Date) - $t).TotalSeconds; Log "<- $s PASS ${sec}s"
        if (-not $DryRun) { Add-Content "$($W.Out)\state.tsv" "$s`tPASS`t$sec`t$((Get-Date).ToString('s'))" -Encoding UTF8 }
    }
    if (-not $DryRun -and -not $script:finishDone -and $(try { Test-TempAccountActive } catch { $false })) { Log "WARN: temporary account f13-$h9-sa stays active until -From Finish (this run ended at $To)" }
    if ($script:workerFailed) { throw $script:workerFailed }
    Write-DownNotice    # -To before Start ends with the stand stopped: say it
    Log "deploy $From..$To OK in $([int]((Get-Date) - $script:t0).TotalSeconds) s"; exit 0
} catch {
    $msg = $_.Exception.Message
    try { Log "FAILED: $msg @$($_.InvocationInfo.ScriptLineNumber)" } catch { Write-Host "FAILED: $msg" }
    try { Write-DownNotice } catch { }
    # review M2: a failure after Account never leaves the temporary SystemAdministrator account active
    if (-not $DryRun -and -not $script:finishDone -and ($script:accountDone -or $(try { $W -and (Test-TempAccountActive) } catch { $false }))) { try { Log 'temporary account active: running Finish (disable temporary accounts, remove the credential file)'; Step-Finish } catch { try { Log "FINISH FAILED TOO: $($_.Exception.Message) - disable f13-$h9-sa by hand" } catch { } } }
    exit 1
}
