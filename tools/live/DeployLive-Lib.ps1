# tools/live/DeployLive-Lib.ps1 - pure decision functions of tools/live/Deploy-Live.ps1 (no I/O, no SQL, no services).
# Dot-sourced by Deploy-Live.ps1 and by tests/Ecr.Architecture.Tests/DeployLiveScriptTests.cs (pwsh on Linux too),
# so every guard that decides "refuse / go on" is tested without live.
# This folder never contains a database restore statement: tools/live is the window kit folder that the launcher
# gates\window\Invoke-EcrWindow.ps1 scans and refuses if it finds one (a restore = only by the human's separate word).

$script:DeployForbiddenDatabases = @('ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd')

# The order of the b66-b68 window toolkits (b68-window.md), unchanged: the backup is always before the downtime (Stop)
# and before Migrate; publishing and generating the migration script happen while live keeps running.
$script:DeploySteps = @('Guard', 'Publish', 'MigGen', 'Pre', 'Backup', 'Stop', 'WorkerStop', 'BackupStopped', 'Migrate', 'Upgrade', 'Grants',
    'WorkerSwitch', 'Start', 'Account', 'Verify', 'Post', 'LiveSha', 'Sweep', 'Finish')

function Get-DeploySteps { , $script:DeploySteps }

function Get-DeployStepRange([string]$From = 'Guard', [string]$To = 'Finish') {
    $i0 = [array]::IndexOf($script:DeploySteps, $From); $i1 = [array]::IndexOf($script:DeploySteps, $To)
    if ($i0 -lt 0 -or $i1 -lt 0 -or $i1 -lt $i0) { throw "REFUSED: bad -From/-To ($From/$To); steps: $($script:DeploySteps -join ' ')" }
    , @($script:DeploySteps[$i0..$i1])
}

# Live is not touched 02:00-02:45 and 03:15-04:15 (nightly jobs / backups of the live server; guard of every toolkit since b32).
function Test-DeployQuietTime([datetime]$Now) {
    $m = $Now.Hour * 60 + $Now.Minute
    -not (($m -ge 120 -and $m -lt 165) -or ($m -ge 195 -and $m -lt 255))
}

function Assert-DeployQuietTime([datetime]$Now) {
    if (-not (Test-DeployQuietTime $Now)) { throw "REFUSED: no live action 02:00-02:45 and 03:15-04:15 (now $($Now.ToString('HH:mm')))" }
}

function Get-DeployShortSha([string]$Sha) {
    if ($Sha -cnotmatch '^[0-9a-f]{9,40}$') { throw "REFUSED: -Sha must be 9..40 lowercase hex chars of a main commit (got '$Sha')" }
    $Sha.Substring(0, 9)
}

function Get-DeployConfirmText([string]$Sha) { "LIVE:EcrLandUi:$(Get-DeployShortSha $Sha)" }

# The human's word for one deploy: exactly 'LIVE:EcrLandUi:<first 9 chars of the SHA>'. No bNN number any more.
function Assert-DeployConfirm([string]$Sha, [string]$ConfirmLive) {
    $need = Get-DeployConfirmText $Sha
    if ($ConfirmLive -cne $need) { throw "REFUSED: -ConfirmLive must be exactly '$need' (the human's word for this deploy; got '$ConfirmLive')" }
}

# Rehearsal target: a private copy of live named EcrReh_*, own ports 5290..5299. Never one of the four protected databases.
function Assert-DeployCopyTarget([string]$Database, [int]$Port) {
    foreach ($f in $script:DeployForbiddenDatabases) {
        if ($Database -ieq $f) { throw "REFUSED: database $Database is protected (ECR, EcrLandUi, FLERT, EcrLegacyProd are never a Copy target)" }
    }
    if ($Database -cnotmatch '^EcrReh_[A-Za-z0-9_]+$') { throw "REFUSED: -Target Copy works on a rehearsal copy named EcrReh_<name> only (got '$Database')" }
    if ($Port -lt 5290 -or $Port -gt 5299) { throw "REFUSED: -Target Copy port must be 5290..5299 (got $Port)" }
}

# EF migration ids from file paths (git ls-tree / Get-ChildItem): 2xxxxxxxxxxxxx_Name.cs, without *.Designer.cs.
function Get-DeployMigrationNames([string[]]$Paths) {
    , @($Paths | ForEach-Object { [IO.Path]::GetFileName("$_".Trim()) } |
            Where-Object { $_ -match '^2\d{13}_\w+\.cs$' -and $_ -notmatch '\.Designer\.cs$' } |
            ForEach-Object { $_.Substring(0, $_.Length - 3) } | Sort-Object -Unique)
}

# What Migrate has to do for the SHA: 'verify' (0 pending -> only checks) or 'apply' (idempotent script from the
# last applied migration, run twice, 2nd run = 0 changes). Refuses a DB that knows migrations the SHA does not
# (a newer build already ran on it) and pending migrations older than the last applied one (out of order).
function Get-DeployMigrationPlan([string[]]$Tree, [string[]]$Db) {
    $tree = @($Tree | Where-Object { $_ } | Sort-Object -Unique); $db = @($Db | Where-Object { $_ } | Sort-Object -Unique)
    if (-not $db.Count) { throw 'REFUSED: the database has no __EFMigrationsHistory rows (not an ECR database?)' }
    $unknown = @($db | Where-Object { $tree -notcontains $_ })
    if ($unknown.Count) { throw "REFUSED: the database has migrations unknown to this SHA: $($unknown -join ',') (a newer build ran on it; deploying an older SHA would need a down-migration)" }
    $last = $db[-1]
    $pending = @($tree | Where-Object { $db -notcontains $_ })
    $old = @($pending | Where-Object { [string]::CompareOrdinal($_, $last) -lt 0 })
    if ($old.Count) { throw "REFUSED: pending migrations older than the last applied one ($last): $($old -join ',') - the idempotent script from $last would skip them" }
    [pscustomobject]@{ Mode = $(if ($pending.Count) { 'apply' } else { 'verify' }); From = $last; Pending = $pending; Db = $db.Count; Tree = $tree.Count }
}

# Rollback = the previous build on the SAME database: allowed only when the database has no migration that the
# previous SHA does not know (no down-migration). Anything else needs a database restore = only by the human's word;
# this script never restores.
function Get-DeployRollbackPlan([string[]]$PrevTree, [string[]]$Db) {
    $extra = @($Db | Where-Object { $_ } | Where-Object { $PrevTree -notcontains $_ } | Sort-Object -Unique)
    if ($extra.Count) {
        return [pscustomobject]@{ Allowed = $false; Extra = $extra
            Reason = "REFUSED: the database has migrations the previous build does not know ($($extra -join ',')): rollback would need a down-migration or a database restore. Restore is done only by the human's separate word, by hand - this script never restores." }
    }
    [pscustomobject]@{ Allowed = $true; Extra = @(); Reason = 'no migration since the previous build: app + worker switch only' }
}

# LIVE-SHA line: '<full sha> <label> <dd.MM> <HH:mm> app-<x> api <pid> (... worker-<x> ...)'. Old bNN lines parse too.
function ConvertFrom-DeployLiveShaLine([string]$Line) {
    $t = @("$Line".Trim() -split '\s+')
    if (-not $t.Count -or $t[0] -cnotmatch '^[0-9a-f]{40}$') { return $null }
    $app = @($t | Where-Object { $_ -match '^app-[\w.-]+$' } | Select-Object -First 1)
    $wm = [regex]::Match($Line, '\bworker-[A-Za-z0-9_.-]+')
    [pscustomobject]@{ Sha = $t[0]; App = $(if ($app.Count) { $app[0] } else { '' }); Worker = $(if ($wm.Success) { $wm.Value.TrimEnd('.', ';', ',') } else { '' }); Rollback = ($Line -match '\bROLLBACK\b') }
}

function New-DeployLiveShaLine([string]$Sha, [datetime]$At, [string]$App, [int]$ApiPid, [string]$Note) {
    "$Sha $($Sha.Substring(0, 9)) $($At.ToString('dd.MM HH:mm')) $App api $ApiPid ($Note)"
}

# Current and previous build from LIVE-SHA (newest line first): previous = the first older line with another SHA.
# After a rollback X -> Y the newest line is 'Y ... ROLLBACK from X': the build before Y is the one before Y's OWN
# deploy line, never the X that was rolled back (review L2).
function Get-DeployLiveHistory([string[]]$Lines) {
    $p = @($Lines | ForEach-Object { ConvertFrom-DeployLiveShaLine $_ } | Where-Object { $_ })
    if (-not $p.Count) { return [pscustomobject]@{ Current = $null; Previous = $null } }
    $from = 1
    if ($p[0].Rollback) {
        $own = -1; for ($i = 1; $i -lt $p.Count; $i++) { if ($p[$i].Sha -eq $p[0].Sha -and -not $p[$i].Rollback) { $own = $i; break } }
        $from = if ($own -ge 0) { $own + 1 } else { $p.Count }
    }
    $prev = @($p | Select-Object -Skip $from | Where-Object { $_.Sha -ne $p[0].Sha } | Select-Object -First 1)
    [pscustomobject]@{ Current = $p[0]; Previous = $(if ($prev.Count) { $prev[0] } else { $null }) }
}

# Live downtime budget (review M1): a step that starts the downtime (Backup, Stop) is allowed only when
# [Start, Start + BudgetSec] does not touch 02:00-02:45 or 03:15-04:15 - so live is never stopped and then left
# half-updated because a quiet window began. Worst measured Stop -> Verify OK on the copy: 883 s (Upgrade 608 s).
function Test-DeployDowntimeFits([datetime]$Start, [int]$BudgetSec) {
    $end = $Start.AddSeconds([Math]::Max(0, $BudgetSec))
    foreach ($d in @($Start.Date.AddDays(-1), $Start.Date, $Start.Date.AddDays(1))) {
        foreach ($w in @(@(120, 165), @(195, 255))) {
            $a = $d.AddMinutes($w[0]); $b = $d.AddMinutes($w[1])
            if ($Start -lt $b -and $end -gt $a) { return $false }
        }
    }
    $true
}

function Assert-DeployDowntimeFits([datetime]$Start, [int]$BudgetSec, [string]$What = 'the downtime') {
    if (-not (Test-DeployDowntimeFits $Start $BudgetSec)) {
        throw "REFUSED: $What from $($Start.ToString('HH:mm')) + budget $BudgetSec s would reach 02:00-02:45 or 03:15-04:15 - nothing stopped; start later"
    }
}

# Resume guard (review H1): a run that does not include Backup but includes a downtime step needs the verified
# backup of THIS deploy (backup.json written by the Backup step of the same SHA folder).
function Test-DeployNeedsBackupProof([string[]]$Steps) {
    if ($Steps -contains 'Backup') { return $false }
    @($Steps | Where-Object { $_ -in @('Stop', 'WorkerStop', 'BackupStopped', 'Migrate', 'Upgrade', 'Grants', 'WorkerSwitch', 'Start') }).Count -gt 0
}

function Assert-DeployBackupRecord($Record, [string]$Sha, [bool]$FileExists, [string]$ActualSha256, [datetime]$Now = (Get-Date), [int]$MaxAgeHours = 6) {
    if (-not $Record) { throw 'REFUSED: no verified backup of this deploy (backup.json) - run from -From Backup (or earlier); never migrate without a backup' }
    if ([string]$Record.sha -ne $Sha) { throw "REFUSED: backup.json belongs to $($Record.sha), not $Sha" }
    if (-not $FileExists) { throw "REFUSED: backup file $($Record.file) is gone" }
    if ([string]$Record.sha256 -ne $ActualSha256) { throw "REFUSED: backup file $($Record.file) changed since the Backup step (sha256 differs)" }
    # re-review R4: yesterday's backup of the same SHA does not cover today's data
    $at = [datetime]::MinValue
    if (-not [datetime]::TryParse([string]$Record.at, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$at)) { throw "REFUSED: backup.json has no valid time ('$($Record.at)')" }
    if (($Now - $at).TotalHours -gt $MaxAgeHours -or $at -gt $Now.AddMinutes(5)) { throw "REFUSED: backup $($Record.file) from $($at.ToString('s')) is older than $MaxAgeHours h (or in the future) - run from -From Backup" }
}

# Migration script vs plan (review M3): after a half-applied run the pending list shrinks; the idempotent script made
# from the original 'From' still covers it (each migration is guarded by its history row). Accept when every pending
# migration is in the script and the script holds only migrations of this SHA.
function Test-DeployMigScriptCovers([string[]]$ScriptIds, [string[]]$Pending, [string[]]$Tree) {
    $missing = @($Pending | Where-Object { $ScriptIds -notcontains $_ })
    $foreign = @($ScriptIds | Where-Object { $Tree -notcontains $_ })
    [pscustomobject]@{ Ok = (-not $missing.Count -and -not $foreign.Count); Missing = $missing; Foreign = $foreign }
}

# GRANTs of the service account for the SHA = the generated block of docs/build/11-install-guide.md
# (tools/gen-install-docs.ps1, guard ServiceAccountGrantsRunbookTests). Only GRANT / DENY / ALTER ROLE ... ADD MEMBER:
# USE and CREATE USER are dropped - the deploy never creates a principal (a missing one = stop, ask the coordinator).
function Get-DeployGrantStatements([string]$Markdown, [string]$Principal) {
    $m = [regex]::Match($Markdown, '(?s)<!-- generated:grants -->(.*?)<!-- /generated:grants -->')
    if (-not $m.Success) { throw 'REFUSED: no <!-- generated:grants --> block in docs/build/11-install-guide.md' }
    if ($Principal -match "[\]\[;']") { throw "REFUSED: bad principal name '$Principal'" }
    $out = @(foreach ($l in ($m.Groups[1].Value -split "`r?`n")) {
            $x = $l.Trim()
            if ($x -match '^(GRANT|DENY)\s' -or $x -match '^ALTER ROLE \w+ ADD MEMBER ') {
                # one statement per line in the generated block; a statement split over lines would be cut here (review L6)
                if (-not $x.EndsWith(';')) { throw "REFUSED: grants line without ';' (multi-line statement?): $x" }
                $x.Replace('<SERVICE_ACCOUNT>', $Principal)
            }
        })
    if (-not $out.Count) { throw 'REFUSED: the grants block has no GRANT statements' }
    , $out
}

# ---------- 14.12 (fx-live-tools-hardcode): no user paths, no data ids in the live kit ----------

# dotnet root candidates: explicit env/parameter first, then the current user's own profile, then Program Files.
# No user-name path literal: the elevated task and any other machine resolve the same way.
function Get-DeployDotnetRootCandidates([string]$LocalAppData = $env:LOCALAPPDATA, [string]$ExplicitRoot = $env:ECR_DOTNET_ROOT, [string]$ProgramFiles = $env:ProgramFiles) {
    $pk = if ($LocalAppData) { [IO.Path]::Combine($LocalAppData, 'Packages') } else { '' }
    $store = if ($pk -and [IO.Directory]::Exists($pk)) { [IO.Directory]::GetDirectories($pk, 'Claude_*') | ForEach-Object { [IO.Path]::Combine($_, 'LocalCache', 'Local', 'Microsoft', 'dotnet') } }
    @($ExplicitRoot) + @($store) + @($(if ($LocalAppData) { [IO.Path]::Combine($LocalAppData, 'Microsoft', 'dotnet') }), $(if ($ProgramFiles) { [IO.Path]::Combine($ProgramFiles, 'dotnet') })) | Where-Object { $_ }
}

function Get-DeployDotnetExeCandidates([string]$LocalAppData = $env:LOCALAPPDATA, [string]$ExplicitExe = $env:ECR_DOTNET_EXE, [string]$ProgramFiles = $env:ProgramFiles) {
    @($ExplicitExe) + @(Get-DeployDotnetRootCandidates $LocalAppData '' $ProgramFiles | ForEach-Object { [IO.Path]::Combine($_, 'dotnet.exe') }) | Where-Object { $_ }
}

function ConvertTo-DeployItems($Json) {
    if ($null -eq $Json) { return @() }
    if ($Json -is [array]) { return @($Json) }
    if ($null -ne $Json.PSObject.Properties['items']) { return @($Json.items) }
    @($Json)
}

# What Step-Verify probes is discovered from the API of the stand being verified: documents of the active project(s),
# their current periods and the sheets of a document. $Get = { param([string]$Path) <parsed JSON of a GET, or $null> }.
function Get-DeployVerifyPlan([scriptblock]$Get) {
    $projects = @(ConvertTo-DeployItems (& $Get '/api/v1/projects'))
    $active = @($projects | Where-Object { "$($_.status)" -match '^(Active|1)$' })
    if (-not $active.Count) { $active = $projects }
    $plan = [pscustomobject]@{ Projects = @(); Documents = @(); DocumentsWithTables = @(); PeriodKey = 0; YearPeriodKey = 0; IssuesDocumentId = 0; SheetDefIds = @() }
    foreach ($p in $active) {
        $pid_ = [int]$p.id
        $cal = & $Get "/api/v1/projects/$pid_/periods"
        $periods = @(@($cal.periods) | Where-Object { $_ })
        $cur = $periods | Where-Object { $p.currentPeriodId -and [int]$_.id -eq [int]$p.currentPeriodId } | Select-Object -First 1
        if (-not $cur) { $cur = $periods | Sort-Object { [int]$_.periodKey } -Descending | Select-Object -First 1 }
        $key = if ($cur) { [int]$cur.periodKey } else { 0 }
        $docs = @(ConvertTo-DeployItems (& $Get "/api/v1/documents?projectId=$pid_&limit=200") | ForEach-Object { [int64]$_.id })
        $plan.Projects += [pscustomobject]@{ Id = $pid_; PeriodKey = $key; DocumentIds = $docs }
        $plan.Documents += $docs
        if ($docs.Count) { $plan.DocumentsWithTables += [pscustomobject]@{ Id = $docs[0]; PeriodKey = $key } }
        if (-not $plan.PeriodKey -and $key) { $plan.PeriodKey = $key }
        if (-not $plan.IssuesDocumentId -and $docs.Count -and $key) {
            $plan.IssuesDocumentId = $docs[0]; $plan.YearPeriodKey = [int]([math]::Floor($key / 100) * 100 + 1)
            $tb = & $Get "/api/v1/documents/$($docs[0])/tables?periodKey=$key"
            $tables = if ($null -ne $tb -and $null -ne $tb.PSObject.Properties['tables']) { @($tb.tables) } else { @(ConvertTo-DeployItems $tb) }
            $plan.SheetDefIds = @($tables | ForEach-Object { $_.sheetDefId } | Where-Object { $null -ne $_ } | ForEach-Object { [int]$_ } | Sort-Object -Unique)
        }
    }
    $plan
}

# Authenticated key GETs of Step-Verify for a discovered plan (the fixed, id-free ones stay literal).
function Get-DeployVerifyKeys($Plan) {
    $k = New-Object Collections.Generic.List[string]
    $k.Add('/api/v1/documents?limit=200'); $k.Add('/api/v1/documents/years')
    foreach ($d in $Plan.Documents) { $k.Add("/api/v1/documents/$d") }
    foreach ($d in $Plan.DocumentsWithTables) { $k.Add("/api/v1/documents/$($d.Id)/header"); if ($d.PeriodKey) { $k.Add("/api/v1/documents/$($d.Id)/tables?periodKey=$($d.PeriodKey)") } }
    if ($Plan.PeriodKey) { $k.Add("/api/v1/documents/summary?periodKey=$($Plan.PeriodKey)") }
    foreach ($u in '/api/v1/projects', '/api/v1/methodologies', '/api/v1/data-sources', '/api/v1/calc-subjects', '/api/v1/sources', '/api/v1/report-datasets', '/api/v1/report-datasets/calc-subjects', '/api/v1/report-datasets/coverage') { $k.Add($u) }
    foreach ($p in $Plan.Projects) { $k.Add("/api/v1/projects/$($p.Id)/periods"); $k.Add("/api/v1/projects/$($p.Id)/templates") }
    foreach ($u in '/api/v1/projects/period-policies') { $k.Add($u) }
    foreach ($p in $Plan.Projects) { $k.Add("/api/v1/projects/$($p.Id)/document-reopens") }
    $k.Add('/api/v1/settings/project-window')
    , @($k | Select-Object -Unique)
}

# fx-sweep-count-human-edits (b74 15.12: "mass recalc 11" were all from tester edits on 3 documents). For any window the
# red flag counts only recalculations nobody caused by hand. A document counts as "edited by a person" only through a
# DIRECT edit job - the queue's own manual rule (DbJobQueue.ManualFilter: author set, not a fan-out child, not a reader's
# foreignOwnerPass) or a humanEdit seed in the payload. Cascade passes carry the editor too, so "any job with an author"
# would hide one edit that wrongly fans out to N documents (review #1257). Document = itg.JobProgress.DocumentId (no
# value - old jobs - is document 0: counted as system). No double quote in the text (Sql passes it to sqlcmd -Q): CHAR(34).
# One row: system recalcs | human-caused recalcs | documents edited by people. Read-only.
function Get-DeploySweepRecalcSql([string]$SinceUtc) {
    if ($SinceUtc -notmatch '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}$') { throw "sweep: since must be yyyy-MM-ddTHH:mm:ss, got '$SinceUtc'" }
    @"
SET NOCOUNT ON;
WITH j AS (SELECT JobCode, ISNULL(DocumentId, 0) AS DocId,
                  CASE WHEN (CreatedByUserId IS NOT NULL AND FanOutParentJobId IS NULL
                             AND ISNULL(CASE WHEN ISJSON(Payload) = 1 THEN JSON_VALUE(Payload, '$.foreignOwnerPass') END, N'false') <> N'true')
                         OR Payload LIKE '%' + CHAR(34) + 'humanEdit' + CHAR(34) + ':true%' THEN 1 ELSE 0 END AS Direct
           FROM itg.JobProgress WHERE CreatedAt >= '$SinceUtc'),
     h AS (SELECT DISTINCT DocId FROM j WHERE DocId <> 0 AND Direct = 1)
SELECT CONCAT((SELECT COUNT(*) FROM j WHERE JobCode LIKE '%RecalculationJob%' AND DocId NOT IN (SELECT DocId FROM h)), '|',
              (SELECT COUNT(*) FROM j WHERE JobCode LIKE '%RecalculationJob%' AND DocId IN (SELECT DocId FROM h)), '|',
              (SELECT COUNT(*) FROM h));
"@
}

# fx-deploy-live-deferred-jobs (21.12, DryRun of a062e6ee9): what the drain before WorkerStop / Migrate waits for.
# Running rows and leased/claimed rows count; a Queued row counts only when it is DUE - AvailableAt NULL or not after now
# by the database clock (the claim rule of DbJobQueue). Deferred rows (ISourceDeletionPurgeJob, AvailableAt = trash
# retention, 30 days ahead; parked 9999-12-31) are never claimed before that moment, so they never block the drain -
# before this fix 3 such rows would have held the worker stop for DrainSec and failed it with live already stopped.
function Get-DeployActiveJobsSql {
    "SELECT (SELECT COUNT(*) FROM itg.JobProgress WHERE [State] = 'Running' OR ([State] = 'Queued' AND (AvailableAt IS NULL OR AvailableAt <= CAST(SYSUTCDATETIME() AS datetime2(3)) OR ClaimToken IS NOT NULL OR LeaseUntil IS NOT NULL))) + (SELECT COUNT(*) FROM itg.PendingDelayedJob)"
}

function Get-DeploySweepVerdict([int]$CalcSubjectRuns, [int]$SystemRecalcs, [int]$HumanRecalcs, [int]$HumanDocuments) {
    $msg = "calcSubject runs $CalcSubjectRuns, system document recalcs $SystemRecalcs; $HumanRecalcs after user edits in $HumanDocuments document(s) (not counted)"
    $red = $CalcSubjectRuns -gt 10 -or $SystemRecalcs -gt 10
    if ($red) { $msg = "RED FLAG mass recalc - $msg - report to the coordinator (no rollback by itself)" }
    [pscustomobject]@{ Red = $red; Message = $msg }
}

# What a CI package must be before it is laid out. $HashLine is the line of <msi>.sha256; $Files are paths relative to the
# folder of Ecr.Api.exe; $Versions maps each Ecr binary to its ProductVersion (<version>+<commit>). Fails closed: the FULL
# commit, so a package of a pull-request merge commit is refused.
function Assert-DeployPackageHash([string]$HashLine, [string]$ActualHash, [string]$FullSha) {
    if ($FullSha -cnotmatch '^[0-9a-f]{40}$') { throw "REFUSED: package: not a full commit SHA: '$FullSha'" }
    $expected = ("$HashLine".Trim() -split '\s+')[0]
    if ($expected -notmatch '^[0-9a-fA-F]{64}$' -or $expected -ine $ActualHash) { throw 'REFUSED: package: the MSI does not match its .sha256' }
}
function Assert-DeployPackage([string]$HashLine, [string]$ActualHash, [string]$FullSha, [string[]]$Files, [hashtable]$Versions) {
    Assert-DeployPackageHash $HashLine $ActualHash $FullSha
    $problems = New-Object Collections.Generic.List[string]
    foreach ($f in 'Ecr.Api.exe', 'Ecr.Api.dll', 'Ecr.Worker.exe', 'Ecr.Worker.dll', 'worker.settings.json', 'appsettings.json', 'wwwroot\index.html') {
        if ($Files -notcontains $f) { $problems.Add("missing $f") }
    }
    if (-not $Versions.Count) { $problems.Add('no Ecr binary') }
    foreach ($name in $Versions.Keys) {
        if ("$($Versions[$name])" -notlike "*+$FullSha") { $problems.Add("$name is '$($Versions[$name])', not built from $FullSha") }
    }
    foreach ($f in $Files) {
        $leaf = ($f -split '[\\/]')[-1]
        if ($leaf -match '\.(pfx|p12|pem|key|snk)$' -or $leaf -ieq 'live-env.json' -or
            ($leaf -match '^appsettings\..*\.json$' -and $leaf -notin 'appsettings.Production.json', 'appsettings.Development.json')) { $problems.Add("a file that must not be in a package: $f") }
    }
    if ($problems.Count) { throw "REFUSED: package: $($problems -join '; ')" }
}

# The machine must be able to carry the update BEFORE the stand is stopped: after the stop nothing waits. $FreeDiskGb maps
# a place to the free space of its drive.
function Assert-DeployStopConditions([double]$FreeRamGb, [string[]]$Builders, [int]$BusySlots, [System.Collections.IDictionary]$FreeDiskGb) {
    $missing = New-Object Collections.Generic.List[string]
    if ($FreeRamGb -lt 2.5) { $missing.Add("free memory $FreeRamGb GB, 2.5 GB needed: close what uses it") }
    if ($Builders.Count) { $missing.Add("a build or test run is going on ($($Builders -join ', ')): wait for it") }
    if ($BusySlots -gt 0) { $missing.Add("$BusySlots heavy slot(s) taken by agents: wait or ask them to stop") }
    foreach ($place in $FreeDiskGb.Keys) { if ($FreeDiskGb[$place] -lt 5) { $missing.Add("$place has $($FreeDiskGb[$place]) GB free, 5 GB needed for logs and database growth") } }
    if ($missing.Count) { throw "REFUSED: the stand is not stopped: $($missing -join '; ')" }
}

# What people did since a moment (UTC): the audit journals, the workflow log and the tables that keep a person's work with
# its author and time. The system user (0), the deploy's temporary account and recalculation results are not counted.
# Whatever is not listed here is unknown, and the report says so. Each row of the result is "<what>|<count>".
# PeriodStart = the system time of the versioned registry tables (hidden column), not their business validity.
$script:DeployChangeSources = @(
    # what | table | author | times (any of them since the backup)
    'cell values|aud.CellChange|ChangedByUserId|ChangedAt'
    'rows|aud.RowChange|ChangedByUserId|ChangedAt'
    'documents, templates, registries (journal)|aud.StructureChange|ChangedByUserId|ChangedAt'
    'access and security|aud.SecurityEvent|ChangedByUserId|ChangedAt'
    'publications|aud.PublicationEvent|ChangedByUserId|ChangedAt'
    'submissions, approvals, returns, recalls|wf.ApprovalEvent|ByUserId|At'
    'documents|doc.Document|ISNULL(ModifiedByUserId, CreatedByUserId)|ModifiedAt,CreatedAt'
    'comments|doc.TableDiscussionMessage|AuthorUserId|CreatedAt,EditedAt,DeletedAt'
    'registry entries|dic.RegistryEntry|ChangedByUserId|PeriodStart'
    'registry values|dic.RegistryValue|ChangedByUserId|PeriodStart'
    'permits|doc.PermitSegment|CreatedByUserId|CreatedAt'
    'permits|cfg.PermitTypeDef|UpdatedByUserId|UpdatedAt,PublishedAt'
    'permits|cfg.PermitGroup|ISNULL(UpdatedByUserId, CreatedByUserId)|UpdatedAt,CreatedAt'
    'templates|cfg.TemplateVersion|ISNULL(UpdatedByUserId, CreatedByUserId)|UpdatedAt,CreatedAt,PublishedAt'
    'methodologies|calc.MethodologyVersion|ISNULL(PublishedByUserId, CreatedByUserId)|CreatedAt,PublishedAt'
    'assignments|doc.EditAssignment|ISNULL(ModifiedByUserId, CreatedByUserId)|ModifiedAt,CreatedAt'
    'source bindings|ext.CellSourceBinding|CreatedByUserId|CreatedAt,ModifiedAt'
    'cell styles|doc.CellStyle|UpdatedByUserId|UpdatedAt'
    'settings and texts|sys_ecr.SystemSetting|ModifiedByUserId|ModifiedAt'
    'settings and texts|sys_ecr.SmtpSettings|UpdatedByUserId|UpdatedAt'
    'settings and texts|sys_ecr.NotificationChannel|ModifiedByUserId|ModifiedAt'
    'settings and texts|sys_ecr.UiString|ModifiedByUserId|ModifiedAt'
    'personal settings|sec.UserPreference|UserId|UpdatedAt'
)

function Get-DeployChangesSql([datetime]$SinceUtc, [string]$DeployUser) {
    $since = $SinceUtc.ToString('yyyy-MM-ddTHH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture)
    $system = "(0, ISNULL((SELECT Id FROM sec.[User] WHERE UserName = N'$($DeployUser.Replace("'", "''"))'), 0))"
    @($script:DeployChangeSources | ForEach-Object {
        $what, $table, $author, $times = $_ -split '\|'
        $moved = @($times -split ',' | ForEach-Object { "$_ >= '$since'" }) -join ' OR '
        $recalc = if ($table -eq 'aud.CellChange') { " AND Origin <> N'Recalculation'" } else { '' }
        "SELECT CONCAT(N'$what|', COUNT_BIG(*)) FROM $table WHERE ($moved) AND ISNULL($author, 0) NOT IN $system$recalc"
    }) -join ' UNION ALL '
}

# The facts a person needs before deciding on a database restore. Read only; the script never restores.
function Format-DeployRestoreReport($Record, [bool]$Stopped, [bool]$Intact, [string[]]$Counts) {
    if (-not $Record) { return @('restore facts: there is NO backup of this deploy') }
    $lines = New-Object Collections.Generic.List[string]
    $lines.Add("restore facts: backup $($Record.file)")
    $lines.Add("  taken $($Record.at) ($(if ($Stopped) { 'with the stand stopped' } else { 'while people could still work' })), sha256 $($Record.sha256)")
    if ($Record.standStartedAt) { $lines.Add("  the stand has been started again since ($($Record.standStartedAt))") }
    $lines.Add($(if ($Intact) { '  the file matches its recorded hash and passes VERIFYONLY' } else { '  the file does NOT match its hash or fails VERIFYONLY: do not use it' }))
    $total = [ordered]@{}; $read = 0
    foreach ($c in @($Counts | Where-Object { "$_" -match '\|\s*\d+\s*$' })) { $what, $n = "$c" -split '\|'; $read++; $total[$what] = [long]$total[$what] + [long]$n }
    if (-not $read) { $lines.Add('  changes since the backup: NOT COUNTED (the database could not be read)') }
    else {
        $sum = 0L; $total.Values | ForEach-Object { $sum += $_ }
        $parts = @($total.Keys | Where-Object { $total[$_] } | ForEach-Object { "$_ $($total[$_])" })
        if ($sum) { $lines.Add("  CHANGES BY PEOPLE SINCE THE BACKUP: $sum ($($parts -join '; ')). A restore would LOSE them.") }
        else { $lines.Add('  counted 0 changes by people in what was looked at') }
        $lines.Add("  looked at: $($total.Keys -join '; '). Anything else is NOT KNOWN.")
    }
    $lines.Add('  this script does not restore: by hand, on the word of the person or the coordinator')
    $lines.ToArray()    # no leading comma: each fact is its own log line
}
