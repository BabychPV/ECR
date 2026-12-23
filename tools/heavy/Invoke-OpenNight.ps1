<#
.SYNOPSIS
    Night run for the two open-document cards (perf-open-large-doc-1213, perf-doc-cold-open): FIRST the concurrency
    measure (p95 of opening a large document at 1 / 10 / 100 users at once, the 82.9 s number of 21.12), then the cold
    open, the head of the largest table and the document list on a quiet PC. Read-only against a COPY: nothing is written.

.DESCRIPTION
    Runs against an application that is ALREADY started on a copy (never on live). A user = one login (Windows account, Negotiate,
    cookie) that does what the client does on opening a document: GET tables, GET tables/status, GET the head of the largest
    table (compact?rows=100); the second metric is the time until every page by cursor is read.
    SQL per user = (execution_count of all statements of the copy, before/after) / users: needs db_datareader on the copy and sysadmin
    is NOT required; only sys.dm_exec_query_stats and sys.dm_exec_plan_attributes are read.

    Hard rules in code: -Database may not be ECR, EcrLandUi, FLERT, EcrLegacyProd, PIFD, EcrDev, EcrReh_2312 or any name without a
    scratch/nightly marker (Assert-OpenNightDb); the URL must be localhost; free memory is checked before every level (>= -MinFreeGb).

    Output: <OutDir>\open-night-<yyyy-MM-dd>.tsv (level, users, p50_s, p95_s, max_s, errors, sql_per_user, first_s_p95, note)
    and one summary line. Exit 0 = ran, 2 = a limit passed (-P95Limit100 / -ColdLimit), 1 = the run failed.

.EXAMPLE
    # on the copy EcrScratch_a5 with the build under test on port 5900 (see the card for the restore / start commands)
    pwsh -File tools\heavy\Invoke-OpenNight.ps1 -Port 5900 -Database EcrScratch_a5 -Document 93 -PeriodKey 202610
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$Port,
    [Parameter(Mandatory)][string]$Database,
    [string]$Server = 'localhost',
    [long]$Document = 93,
    [int]$PeriodKey = 202610,
    [int[]]$Levels = @(1, 10, 100),
    [int]$Repeats = 3,
    [double]$MinFreeGb = 4,
    [double]$P95Limit100 = 10,      # report only: the card has no target for 100 users, 82.9 s is the number to beat
    [double]$ColdLimit = 2,         # card perf-open-large-doc AC-2 (first cell of the largest table, s)
    [string]$OutDir = 'H:\ECR\.sync-local\nightly',
    [string]$RestartCommand = ''    # optional: a command that restarts the app on the copy (cold open); '' = cold open is skipped
)
$ErrorActionPreference = 'Stop'
$inv = [Globalization.CultureInfo]::InvariantCulture

function Assert-OpenNightDb([string]$name) {
    $forbidden = 'ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd', 'PIFD', 'EcrDev', 'EcrReh_2312', 'EcrReh_2312e', 'EcrReh_2212'
    if ($forbidden -contains $name) { throw "Refusing: $name is not a scratch copy." }
    if ($name -notmatch '^(EcrScratch|EcrNightly|EcrSlot)') { throw "Refusing: $name has no scratch/nightly prefix." }
}
Assert-OpenNightDb $Database
$base = "http://localhost:$Port"
New-Item -ItemType Directory -Force $OutDir | Out-Null
$tsv = Join-Path $OutDir ("open-night-{0}.tsv" -f (Get-Date -Format 'yyyy-MM-dd'))

function Mem() { [math]::Round((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB, 2) }
function Sq([string]$q) { (& sqlcmd -S $Server -E -C -I -d $Database -h -1 -W -Q "SET NOCOUNT ON; $q") -join ' ' }
function Cmds() { [long](Sq "SELECT SUM(qs.execution_count) FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) a WHERE a.attribute='dbid' AND a.value=DB_ID('$Database')") }

function New-Session {
    $jar = New-Object Net.CookieContainer
    $h = New-Object Net.Http.HttpClientHandler; $h.UseDefaultCredentials = $true; $h.CookieContainer = $jar
    $c = New-Object Net.Http.HttpClient($h); $c.Timeout = [TimeSpan]::FromMinutes(5)
    $r = $c.PostAsync("$base/api/v1/login/windows", (New-Object Net.Http.StringContent('', [Text.Encoding]::UTF8, 'application/json'))).Result
    if ([int]$r.StatusCode -ne 200) { throw "login $([int]$r.StatusCode)" }
    return $c
}
function Get-Json($c, [string]$path) {
    $r = $c.GetAsync("$base$path").Result
    if (-not $r.IsSuccessStatusCode) { throw "$path -> $([int]$r.StatusCode)" }
    return $r.Content.ReadAsStringAsync().Result | ConvertFrom-Json
}

# the largest table of the document in the period (by row count)
$c0 = New-Session
$tables = Get-Json $c0 "/api/v1/documents/$Document/tables?periodKey=$PeriodKey"
$status = Get-Json $c0 "/api/v1/documents/$Document/tables/status?periodKey=$PeriodKey"
$top = $status | Sort-Object RowCount -Descending | Select-Object -First 1
$inst = ($tables | Where-Object { $_.tableDefId -eq $top.tableDefId } | Select-Object -First 1).tableInstanceId
if (-not $inst) { throw 'no table instance for the largest table' }
"largest table: tableDefId=$($top.tableDefId) rows=$($top.rowCount) instance=$inst"

$userScript = {
    param($base, $doc, $period, $inst)
    $jar = New-Object Net.CookieContainer
    $h = New-Object Net.Http.HttpClientHandler; $h.UseDefaultCredentials = $true; $h.CookieContainer = $jar
    $c = New-Object Net.Http.HttpClient($h); $c.Timeout = [TimeSpan]::FromMinutes(5)
    $sw = [Diagnostics.Stopwatch]::StartNew(); $first = $null; $err = 0
    try {
        $r = $c.PostAsync("$base/api/v1/login/windows", (New-Object Net.Http.StringContent('', [Text.Encoding]::UTF8, 'application/json'))).Result
        if ([int]$r.StatusCode -ne 200) { throw 'login' }
        $sw.Restart()
        foreach ($p in "/api/v1/documents/$doc/tables?periodKey=$period", "/api/v1/documents/$doc/tables/status?periodKey=$period") {
            if (-not $c.GetAsync("$base$p").Result.IsSuccessStatusCode) { throw $p }
        }
        $r = $c.GetAsync("$base/api/v1/documents/$doc/tables/$inst/compact?rows=100").Result
        if (-not $r.IsSuccessStatusCode) { throw 'head' }
        $first = $sw.Elapsed.TotalSeconds
        $j = $r.Content.ReadAsStringAsync().Result | ConvertFrom-Json
        $cursor = $j.nextCursor
        while ($cursor) {
            $r = $c.GetAsync("$base/api/v1/documents/$doc/tables/$inst/compact?cursor=$([uri]::EscapeDataString($cursor))&limit=2000").Result
            if (-not $r.IsSuccessStatusCode) { throw 'page' }
            $cursor = ($r.Content.ReadAsStringAsync().Result | ConvertFrom-Json).nextCursor
        }
    } catch { $err = 1 }
    [pscustomobject]@{ First = $first; Total = $sw.Elapsed.TotalSeconds; Err = $err }
}
function Pct($v, [double]$p) { $s = @($v | Sort-Object); if ($s.Count -eq 0) { return [double]::NaN }; $s[[math]::Min($s.Count - 1, [math]::Ceiling($p * $s.Count) - 1)] }

$rows = @(); $flag = $false
"level`tusers`tp50_s`tp95_s`tmax_s`terrors`tsql_per_user`tfirst_s_p95`tnote" | Set-Content $tsv -Encoding utf8
# 1. FIRST: the concurrency measure, the largest level repeated $Repeats times.
foreach ($users in $Levels) {
    for ($rep = 1; $rep -le $(if ($users -ge 10) { $Repeats } else { 1 }); $rep++) {
        if ((Mem) -lt $MinFreeGb) { throw "free memory $(Mem) GB < $MinFreeGb GB before level $users" }
        $c1 = Cmds
        $res = 1..$users | ForEach-Object -ThrottleLimit $users -Parallel { & $using:userScript $using:base $using:Document $using:PeriodKey $using:inst }
        $sql = [math]::Round(((Cmds) - $c1) / $users, 1)
        $ok = @($res | Where-Object { $_.Err -eq 0 })
        $p95 = Pct ($ok.Total) 0.95
        $line = "{0}`t{1}`t{2}`t{3}`t{4}`t{5}`t{6}`t{7}`trun {8}" -f "open", $users, [math]::Round((Pct $ok.Total 0.5), 2), [math]::Round($p95, 2), [math]::Round((($ok.Total | Measure-Object -Maximum).Maximum), 2), ($users - $ok.Count), $sql, [math]::Round((Pct ($ok.First) 0.95), 2), $rep
        $line | Add-Content $tsv -Encoding utf8; $line
        if ($users -ge 100 -and $p95 -gt $P95Limit100) { $flag = $true }
    }
}
# 2. Cold open (after a restart of the app on the copy) x3 and the document list
if ($RestartCommand) {
    $cold = @()
    1..3 | ForEach-Object {
        Invoke-Expression $RestartCommand; Start-Sleep 20
        $c = New-Session; $sw = [Diagnostics.Stopwatch]::StartNew()
        $null = Get-Json $c "/api/v1/documents/$Document/tables?periodKey=$PeriodKey"
        $null = Get-Json $c "/api/v1/documents/$Document/tables/$inst/compact?rows=100"
        $cold += $sw.Elapsed.TotalSeconds
    }
    $m = [math]::Round((Pct $cold 0.5), 2)
    "cold`t1`t$m`t`t`t0`t`t$m`tmedian of 3, first cell of the largest table" | Add-Content $tsv -Encoding utf8
    if ($m -gt $ColdLimit) { $flag = $true }
}
$c = New-Session; $sw = [Diagnostics.Stopwatch]::StartNew()
$null = Get-Json $c "/api/v1/documents?limit=50&periodKey=$PeriodKey"
"list`t1`t$([math]::Round($sw.Elapsed.TotalSeconds,2))`t`t`t0`t`t`tdocument list, limit 50 (card limit 1 s)" | Add-Content $tsv -Encoding utf8
"done: $tsv"; Get-Content $tsv
exit $(if ($flag) { 2 } else { 0 })
