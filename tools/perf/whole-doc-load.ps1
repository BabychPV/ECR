<#
.SYNOPSIS
    AC-C / AC-C2 (integ-recalc-whole-doc-onejob): N simultaneous "Recalculate whole document" presses on N DIFFERENT documents of
    a database COPY, served by K worker processes; reports p50/p95 per press, documents per minute, CPU/SQL and deadlocks.

.DESCRIPTION
    Unattended night run. The script:
      1. refuses protected databases (ECR, EcrLandUi, FLERT, EcrLegacyProd, PIFD), any database without -ConfirmCopy, and a copy that
         can still reach real sources or people (tools/copy-harmless.ps1 -Check);
      2. picks up to -Documents documents that have instances in -Year (each document is pressed once);
      3. starts -Workers application processes (-AppDll) against the copy, database queue mode, own port each;
      4. enqueues all presses AT ONCE, in the same shape as the button (target doc{id}-y{year}, ForceFull, the year payload);
      5. samples machine CPU, SQL CPU and queue states every -SampleSeconds until every press is finished or -TimeoutMinutes;
      6. reports: per-press latency (enqueue -> finished) p50/p95/max, documents/min, failed, never claimed, per-worker share,
         deadlocks (SQL counter delta + Failed rows with 1205), CPU avg/max; JSON + Markdown in -OutDir;
      7. stops ONLY the processes it started (by PID).
    It never deletes data and never touches a database other than -Database.

.EXAMPLE
    powershell -File tools\perf\whole-doc-load.ps1 -Server localhost -Database EcrScratch_load -ConfirmCopy -Year 2026 `
        -Documents 1000 -Workers 4 -AppDll C:\ecr-wt\load-app\Ecr.Api.dll -OutDir C:\ecr-wt\load-out
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost',
    [Parameter(Mandatory)] [string] $Database,
    [switch] $ConfirmCopy,
    [Parameter(Mandatory)] [int] $Year,
    [int] $Documents = 1000,
    [int] $Workers = 2,
    [Parameter(Mandatory)] [string] $AppDll,
    [int] $PortBase = 5700,
    [int] $StepBudgetMs = 3000,
    [int] $UserId = 1,
    [int] $SampleSeconds = 5,
    [int] $TimeoutMinutes = 180,
    [string] $OutDir = (Join-Path $PSScriptRoot 'out')
)

$ErrorActionPreference = 'Stop'
$protected = @('ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd', 'PIFD')
if ($protected -contains $Database) { throw "Refused: $Database is a protected database. Use a copy." }
if (-not $ConfirmCopy) { throw "Refused: pass -ConfirmCopy to state that $Database is a disposable copy." }
if (-not (Test-Path $AppDll)) { throw "Application not found: $AppDll" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$harmless = Join-Path (Split-Path $PSScriptRoot) 'copy-harmless.ps1'
& $harmless -Server $Server -Database $Database -CopyPattern '.' -Check   # -ConfirmCopy already says that it is a copy

$cs = "Server=$Server;Database=$Database;Integrated Security=true;TrustServerCertificate=True;Application Name=ecr-load"
function Invoke-Sql([string] $sql, [hashtable] $p = @{}) {
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    $conn.Open()
    try {
        $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 600
        foreach ($k in $p.Keys) { [void]$cmd.Parameters.AddWithValue($k, $p[$k]) }
        $t = New-Object System.Data.DataTable; $t.Load($cmd.ExecuteReader()); return , $t
    } finally { $conn.Dispose() }
}

function Get-Deadlocks {
    (Invoke-Sql "SELECT CAST(cntr_value AS bigint) AS v FROM sys.dm_os_performance_counters
                 WHERE counter_name = 'Number of Deadlocks/sec' AND instance_name = '_Total'").Rows[0].v
}

function Get-SqlCpu {
    # Last minute of the scheduler monitor: SQL process CPU %, system idle %.
    $r = Invoke-Sql "SELECT TOP (1)
            x.value('(//Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS SqlCpu
        FROM (SELECT CONVERT(xml, record) AS x, [timestamp] FROM sys.dm_os_ring_buffers
              WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') AS b
        ORDER BY [timestamp] DESC"
    if ($r.Rows.Count -gt 0) { [int]$r.Rows[0].SqlCpu } else { $null }
}

function Get-Percentile([double[]] $values, [double] $p) {
    if ($values.Count -eq 0) { return $null }
    $sorted = $values | Sort-Object
    $rank = [math]::Ceiling($p / 100 * $sorted.Count) - 1
    return $sorted[[math]::Max(0, [math]::Min($rank, $sorted.Count - 1))]
}

# 1. Documents of the year (distinct, deterministic order).
$docs = Invoke-Sql "SELECT TOP (@n) d.Id FROM doc.Document AS d
    WHERE EXISTS (SELECT 1 FROM doc.TableInstance AS i WHERE i.DocumentId = d.Id AND i.PeriodKey / 100 = @y)
    ORDER BY d.Id" @{ '@n' = $Documents; '@y' = $Year }
$ids = @($docs.Rows | ForEach-Object { [long]$_.Id })
if ($ids.Count -eq 0) { throw "No documents with instances in $Year in $Database." }
if ($ids.Count -lt $Documents) { Write-Warning "Only $($ids.Count) documents in $Year (asked $Documents): the report says so." }

$busy = (Invoke-Sql "SELECT COUNT(*) AS c FROM itg.JobProgress WHERE [State] IN ('Queued', 'Running')").Rows[0].c
if ($busy -gt 0) { Write-Warning "$busy jobs already queued/running in the copy: they compete with the load." }

# 2. Workers.
$started = @()
$appFile = (Get-Item -LiteralPath $AppDll).FullName   # Ecr.Api.dll of a build, or Ecr.Api.exe of an unpacked MSI with its own runtime
try {
    for ($w = 0; $w -lt $Workers; $w++) {
        $port = $PortBase + $w
        if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { throw "Port $port is busy. Pass another -PortBase." }
        $envs = @{
            # With the prefix ECR_: it wins over the configuration files of this PC and over a value left in this window.
            'ECR_ConnectionStrings__Ecr' = $cs; 'ECR_Jobs__Queue__Mode' = 'Database'; 'ECR_Jobs__Recalculation__Executor' = 'InProcess'
            'ECR_Jobs__Recalculation__StepBudgetMs' = "$StepBudgetMs"; 'ASPNETCORE_URLS' = "http://localhost:$port"
            'ECR_Jobs__NightlyRecalculation__Enabled' = 'false'; 'ECR_Smtp__Host' = ' '
            'ECR_Auth__RequireHttps' = 'false'; 'ECR_Auth__DataProtection__AllowUnprotectedKeys' = 'true'
        }
        foreach ($k in $envs.Keys) { [Environment]::SetEnvironmentVariable($k, $envs[$k], 'Process') }
        $log = Join-Path $OutDir "worker-$w.log"
        # The working folder is that of the application: it reads its appsettings.json from there.
        $start = @{ PassThru = $true; WindowStyle = 'Hidden'; WorkingDirectory = (Split-Path $appFile); RedirectStandardOutput = $log; RedirectStandardError = "$log.err" }
        if ($appFile -like '*.exe') { $start.FilePath = $appFile } else { $start.FilePath = 'dotnet'; $start.ArgumentList = "`"$appFile`"" }
        $proc = Start-Process @start
        $started += [pscustomobject]@{ Worker = $w; Pid = $proc.Id; Port = $port; Process = $proc }
    }

    foreach ($s in $started) {
        $deadline = (Get-Date).AddMinutes(5)
        while ($true) {
            try { Invoke-WebRequest -UseBasicParsing -TimeoutSec 5 "http://localhost:$($s.Port)/health/live" | Out-Null; break }
            catch { if ((Get-Date) -gt $deadline -or $s.Process.HasExited) { throw "Worker $($s.Worker) did not start (see worker-$($s.Worker).log)." }; Start-Sleep 2 }
        }
    }

    & $harmless -Server $Server -Database $Database -CopyPattern '.' -Check   # the start of an application may switch something on

    # 3. Presses: all at once, button shape (RecalculateDocumentHandler.YearScopedTargetOf, ForceFull).
    $deadlocksBefore = Get-Deadlocks
    $run = [guid]::NewGuid().ToString('N').Substring(0, 8)
    $values = ($ids | ForEach-Object {
        $payload = "{""documentId"":$_,""sheetDefId"":null,""periodKey"":null,""year"":$Year,""triggeredByUserId"":$UserId,""forceFull"":true,""skipUnchanged"":false}"
        "(N'load-$run-$_', N'Ecr.Application.Ports.IRecalculationJob', 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), $UserId, $_, 'recalc', N'$payload', SYSUTCDATETIME(), N'doc$_-y$Year', 0)"
    })
    $t0 = Get-Date
    for ($i = 0; $i -lt $values.Count; $i += 500) {
        $chunk = $values[$i..([math]::Min($i + 499, $values.Count - 1))] -join ",`n"
        Invoke-Sql "INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
            CreatedByUserId, DocumentId, Lane, Payload, AvailableAt, TargetKey, ReclaimCount) VALUES $chunk" | Out-Null
    }

    # 4. Samples.
    $samples = @()
    $timeout = $t0.AddMinutes($TimeoutMinutes)
    while ((Get-Date) -lt $timeout) {
        Start-Sleep -Seconds $SampleSeconds
        $states = Invoke-Sql "SELECT [State], COUNT(*) AS c FROM itg.JobProgress WHERE JobId LIKE @p GROUP BY [State]" @{ '@p' = "load-$run-%" }
        $open = 0; $byState = @{}
        foreach ($r in $states.Rows) { $byState[$r.State] = [int]$r.c; if ($r.State -in 'Queued', 'Running') { $open += [int]$r.c } }
        $cpu = (Get-Counter '\Processor(_Total)\% Processor Time' -ErrorAction SilentlyContinue).CounterSamples[0].CookedValue
        $samples += [pscustomobject]@{ At = (Get-Date).ToString('o'); MachineCpu = [math]::Round($cpu, 1); SqlCpu = Get-SqlCpu; Open = $open; States = $byState }
        if ($open -eq 0) { break }
    }

    # 5. Report.
    $rows = Invoke-Sql "SELECT JobId, [State], InstanceId, ErrorCode, Error,
            DATEDIFF_BIG(millisecond, CreatedAt, UpdatedAt) AS Ms, CreatedAt, UpdatedAt
        FROM itg.JobProgress WHERE JobId LIKE @p" @{ '@p' = "load-$run-%" }
    $done = @($rows.Rows | Where-Object { $_.State -eq 'Succeeded' })
    $lat = [double[]]@($done | ForEach-Object { [double]$_.Ms / 1000 })
    $wall = if ($done.Count) { (($done | Measure-Object -Property UpdatedAt -Maximum).Maximum - ($rows.Rows | Measure-Object -Property CreatedAt -Minimum).Minimum).TotalMinutes } else { 0 }
    $report = [ordered]@{
        run = $run; database = $Database; year = $Year; documentsAsked = $Documents; documents = $ids.Count; workers = $Workers
        stepBudgetMs = $StepBudgetMs; succeeded = $done.Count
        failed = @($rows.Rows | Where-Object { $_.State -eq 'Failed' }).Count
        notFinished = @($rows.Rows | Where-Object { $_.State -in 'Queued', 'Running' }).Count
        neverClaimed = @($rows.Rows | Where-Object { $_.State -eq 'Queued' }).Count
        p50s = Get-Percentile $lat 50; p95s = Get-Percentile $lat 95; maxs = ($lat | Measure-Object -Maximum).Maximum
        docsPerMinute = if ($wall -gt 0) { [math]::Round($done.Count / $wall, 1) } else { $null }
        wallMinutes = [math]::Round($wall, 2)
        deadlocks = (Get-Deadlocks) - $deadlocksBefore
        deadlockFailures = @($rows.Rows | Where-Object { "$($_.Error)" -match '1205|deadlock' }).Count
        machineCpuAvg = [math]::Round((($samples | Measure-Object MachineCpu -Average).Average), 1)
        machineCpuMax = ($samples | Measure-Object MachineCpu -Maximum).Maximum
        sqlCpuAvg = [math]::Round((($samples | Where-Object SqlCpu -ne $null | Measure-Object SqlCpu -Average).Average), 1)
        sqlCpuMax = ($samples | Where-Object SqlCpu -ne $null | Measure-Object SqlCpu -Maximum).Maximum
        perWorker = @($done | Group-Object InstanceId | ForEach-Object { [ordered]@{ instance = $_.Name; presses = $_.Count } })
        timedOut = (Get-Date) -ge $timeout
    }
    $report | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $OutDir "whole-doc-load-$run.json")
    $samples | ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 (Join-Path $OutDir "whole-doc-load-$run.samples.json")
    $md = @(
        "# Whole-document load $run ($Database, $Year)", '',
        "| documents | workers | succeeded | failed | not finished | p50 s | p95 s | max s | docs/min | deadlocks | CPU avg/max | SQL CPU avg/max |",
        '|---|---|---|---|---|---|---|---|---|---|---|---|',
        "| $($report.documents) | $Workers | $($report.succeeded) | $($report.failed) | $($report.notFinished) | $($report.p50s) | $($report.p95s) | $($report.maxs) | $($report.docsPerMinute) | $($report.deadlocks) (+$($report.deadlockFailures) failed) | $($report.machineCpuAvg)/$($report.machineCpuMax) | $($report.sqlCpuAvg)/$($report.sqlCpuMax) |",
        '', 'Per worker: ' + (($report.perWorker | ForEach-Object { "$($_.instance)=$($_.presses)" }) -join ', ')
    )
    $md | Set-Content -Encoding utf8 (Join-Path $OutDir "whole-doc-load-$run.md")
    $md | Write-Output
    if ($report.failed -gt 0 -or $report.notFinished -gt 0 -or $report.deadlocks -gt 0) { exit 2 }
}
finally {
    foreach ($s in $started) {
        if (-not $s.Process.HasExited) { Stop-Process -Id $s.Pid -Force -ErrorAction SilentlyContinue }
    }
}
