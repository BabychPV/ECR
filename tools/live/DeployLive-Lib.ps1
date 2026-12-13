# tools/live/DeployLive-Lib.ps1 - pure decision functions of tools/live/Deploy-Live.ps1 (no I/O, no SQL, no services).
# Dot-sourced by Deploy-Live.ps1 and by tests/Ecr.Architecture.Tests/DeployLiveScriptTests.cs (pwsh on Linux too),
# so every guard that decides "refuse / go on" is tested without live.
# This folder never contains a database restore statement: tools/live is the window kit folder that the launcher
# gates\window\Invoke-EcrWindow.ps1 scans and refuses if it finds one (a restore = only by the human's separate word).

$script:DeployForbiddenDatabases = @('ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd')

# The order of the b66-b68 window toolkits (b68-window.md), unchanged: the backup is always before the downtime (Stop)
# and before Migrate; publishing and generating the migration script happen while live keeps running.
$script:DeploySteps = @('Guard', 'Publish', 'MigGen', 'Pre', 'Backup', 'Stop', 'WorkerStop', 'Migrate', 'Upgrade', 'Grants',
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
    @($Steps | Where-Object { $_ -in @('Stop', 'WorkerStop', 'Migrate', 'Upgrade', 'Grants', 'WorkerSwitch', 'Start') }).Count -gt 0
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
