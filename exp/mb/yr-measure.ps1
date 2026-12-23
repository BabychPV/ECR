<#
  AC-P measurement (integ-recalc-template-batch, #1412): one NIGHTLY recalculation of project 1 on the scratch copy
  EcrScratch_yr1222, restored from the same backup before every run. Scratch only; Api started here and stopped by PID.
#>
param(
    [Parameter(Mandatory)] [string] $Root,
    [Parameter(Mandatory)] [string] $Tag,
    [int] $Port = 5877,
    [string] $Mode = 'Database',
    [string] $HardStop = '23:50',
    [long] $PressDocument = 98,
    [int] $PressPeriod = 202606,
    [int] $PressEverySeconds = 20,
    [string] $Out = 'C:\ecr-wt\tb-out\yr',
    [int] $TimeoutMinutes = 180)

$ErrorActionPreference = 'Stop'
$Db = 'EcrScratch_yr1222'
$Backup = 'I:\EcrData\Yr1222\yr-upgraded.bak'
New-Item -ItemType Directory -Force $Out, "$Out\xe" | Out-Null

function Invoke-Sql([string] $Query, [string] $Database = $Db) {
    # SqlClient, not sqlcmd: JSON payloads carry double quotes that sqlcmd -Q mangles.
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=localhost;Database=$Database;Integrated Security=true;TrustServerCertificate=True;Application Name=SQLCMD"
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandTimeout = 600; $cmd.CommandText = "SET NOCOUNT ON; $Query"
        $rd = $cmd.ExecuteReader(); $out = New-Object System.Collections.Generic.List[string]
        do { while ($rd.Read()) { $vals = for ($i = 0; $i -lt $rd.FieldCount; $i++) { if ($rd.IsDBNull($i)) { 'NULL' } else { [string]$rd.GetValue($i) } }; $out.Add(($vals -join '|')) } } while ($rd.NextResult())
        return , $out.ToArray()
    }
    finally { $cn.Close() }
}

# 0. Same data for every run.
sqlcmd -S localhost -E -b -Q "ALTER DATABASE [$Db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [$Db] FROM DISK = N'$Backup' WITH REPLACE; ALTER DATABASE [$Db] SET MULTI_USER;" | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'restore failed' }

# 1. API: database queue, recalculation in process (same executor for both SHAs).
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;" + $env:PATH
$env:ECR_ConnectionStrings__Ecr = "Server=localhost;Database=$Db;Trusted_Connection=True;TrustServerCertificate=True"
$env:ECR_Auth__DataProtection__AllowUnprotectedKeys = 'true'
$env:ECR_Auth__Negotiate__AllowNtlm = 'true'
$env:ECR_Auth__RequireHttps = 'false'
$env:ECR_Jobs__Queue__Mode = $Mode
$env:ECR_Jobs__Recalculation__Executor = 'InProcess'
$env:ECR_Jobs__NightlyRecalculation__Enabled = 'false'
$env:ASPNETCORE_URLS = "http://localhost:$Port"
$bin = Join-Path $Root 'src\Ecr.Api\bin\Release\net10.0'
$api = Start-Process dotnet -ArgumentList (Join-Path $bin 'Ecr.Api.dll') -WorkingDirectory $bin `
    -RedirectStandardOutput "$Out\api-$Tag.log" -RedirectStandardError "$Out\api-$Tag.err" -WindowStyle Hidden -PassThru
"api pid $($api.Id)" | Out-File -Append "$Out\pids.txt"
try {
    $base = "http://localhost:$Port"
    $ready = $false
    for ($i = 0; $i -lt 180; $i++) {
        Start-Sleep 2
        try { if ((Invoke-WebRequest "$base/health/ready" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { $ready = $true; break } } catch {}
    }
    if (-not $ready) { throw 'api not ready' }
    # Settle: startup work (seed, warm-up) done and the queue idle.
    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep 5
        $busy = [int](Invoke-Sql "SELECT COUNT(*) FROM itg.JobProgress WHERE State = 'Running' AND LeaseUntil > SYSUTCDATETIME()")[0]
        if ($busy -eq 0 -and $i -ge 3) { break }
    }

    # 2. XE on this database only (sqlcmd excluded).
    Remove-Item "$Out\xe\$Tag*.xel" -ErrorAction SilentlyContinue
    sqlcmd -S localhost -E -b -Q @"
IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = 'yracp') DROP EVENT SESSION yracp ON SERVER;
CREATE EVENT SESSION yracp ON SERVER
ADD EVENT sqlserver.rpc_completed (SET collect_statement = 1 WHERE sqlserver.database_name = N'$Db' AND sqlserver.client_app_name <> N'SQLCMD'),
ADD EVENT sqlserver.sql_batch_completed (WHERE sqlserver.database_name = N'$Db' AND sqlserver.client_app_name <> N'SQLCMD')
ADD TARGET package0.event_file (SET filename = N'$Out\xe\$Tag.xel', max_file_size = 1024, max_rollover_files = 50)
WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, EVENT_RETENTION_MODE = ALLOW_SINGLE_EVENT_LOSS);
ALTER EVENT SESSION yracp ON SERVER STATE = START;
"@ | Out-Null

    # 3. Nightly trigger of project 1, exactly the payload NightlyRecalculationScheduling.PayloadOf builds (skip-unchanged off:
    #    every document is computed in both runs).
    $started = (Invoke-Sql "SELECT CONVERT(varchar(30), SYSUTCDATETIME(), 126)")[0]
    $parent = 'IRecalculationJob-acp' + [guid]::NewGuid().ToString('N')
    $payload = '{"projectId":1,"periodKey":null,"triggeredByUserId":null,"nightly":true,"nightlySkipUnchanged":false}'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Sql @"
DECLARE @now datetime2(3) = SYSUTCDATETIME();
INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
    CreatedByUserId, CorrelationId, DocumentId, Lane, Payload, AvailableAt, TargetKey, ReclaimCount)
VALUES ('$parent', 'Ecr.Application.Ports.IRecalculationJob', 'Queued', 0, @now, @now, @now, @now,
    NULL, NULL, NULL, 'recalc', N'$payload', @now, 'IRecalculationJob~project1-nightly-acp', 0);
"@ | Out-Null

    # 4. Sample every second: running recalc-lane jobs; a manual press of one document every N seconds while it runs.
    $maxRunning = 0; $lowRam = 0; $presses = @(); $current = $null; $nextPress = 10; $nightlyWall = $null
    $samples = New-Object System.Collections.Generic.List[string]
    while ($sw.Elapsed.TotalMinutes -lt $TimeoutMinutes) {
        Start-Sleep -Milliseconds 1000
        $t = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        $row = (Invoke-Sql @"
SELECT CONCAT(
  (SELECT COUNT(*) FROM itg.JobProgress WHERE Lane = 'recalc' AND State = 'Running' AND CreatedAt >= '$started'), '|',
  (SELECT COUNT(*) FROM itg.JobProgress WHERE (JobId = '$parent' OR FanOutParentJobId = '$parent') AND State IN ('Queued','Running')), '|',
  (SELECT COUNT(*) FROM itg.JobProgress WHERE Lane = 'recalc' AND State IN ('Queued','Running') AND CreatedAt >= '$started'
       AND CreatedByUserId IS NULL AND AvailableAt < '9000-01-01'))
"@)[0].Split('|')
        $running = [int]$row[0]; $nightlyLive = [int]$row[1]; $systemLive = [int]$row[2]
        if ($running -gt $maxRunning) { $maxRunning = $running }
        if ($sw.Elapsed.TotalMinutes -ge 50) { throw 'hard stop' }
        $freeGb = [math]::Round((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB, 2)
        $samples.Add("$t|$running|$nightlyLive|$systemLive|$freeGb")
        $lowRam = if ($freeGb -lt 1) { $lowRam + 1 } else { 0 }
        if ($lowRam -ge 10) { $samples | Set-Content "$Out\samples-$Tag.txt"; throw "free RAM $freeGb GB < 1 GB at t=$t s: run aborted (machine needed elsewhere)" }
        $nightlyDone = ($nightlyLive -eq 0 -and $systemLive -eq 0 -and $t -gt 15)
        if ($nightlyDone -and -not $nightlyWall) { $nightlyWall = $t }

        if ($current) {
            $st = (Invoke-Sql "SELECT State FROM itg.JobProgress WHERE JobId = '$($current.Id)'")[0]
            if (-not $current.Claimed -and $st -ne 'Queued') { $current.Claimed = $t }
            if ($st -in 'Succeeded', 'Failed', 'Cancelled') { $current.Done = $t; $current.State = $st; $presses += $current; $current = $null }
        }
        elseif (-not $nightlyWall -and $t -ge $nextPress) {
            # The row a user's press creates (RecalculateDocumentHandler, user 9): Windows login is refused in this sandbox.
            $pid2 = 'IRecalculationJob-press' + [guid]::NewGuid().ToString('N')
            $pp = '{"projectId":0,"documentId":' + $PressDocument + ',"periodKey":' + $PressPeriod + ',"triggeredByUserId":9,"forceFull":true}'
            Invoke-Sql @"
DECLARE @now datetime2(3) = SYSUTCDATETIME();
INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
    CreatedByUserId, CorrelationId, DocumentId, Lane, Payload, AvailableAt, TargetKey, ReclaimCount)
VALUES ('$pid2', 'Ecr.Application.Ports.IRecalculationJob', 'Queued', 0, @now, @now, @now, @now,
    9, NULL, $PressDocument, 'recalc', N'$pp', @now, 'IRecalculationJob~doc$PressDocument-p$PressPeriod', 0);
"@ | Out-Null
            $current = [pscustomobject]@{ Id = $pid2; At = $t; Claimed = $null; Done = $null; State = $null }
            $nextPress = $t + $PressEverySeconds
        }
        if ($nightlyWall -and -not $current) { break }
    }
    if (-not $nightlyWall) { throw "timeout after $TimeoutMinutes min" }
    Start-Sleep 3
    sqlcmd -S localhost -E -Q "ALTER EVENT SESSION yracp ON SERVER STATE = STOP" | Out-Null
    $samples | Set-Content "$Out\samples-$Tag.txt"
    $presses | ForEach-Object { "$($_.Id)|$($_.At)|$($_.Claimed)|$($_.Done)|$($_.State)" } | Set-Content "$Out\presses-$Tag.txt"

    $runParent = $parent; $runStarted = $started; $runWall = $nightlyWall; $runMax = $maxRunning
}
finally {
    if (-not $api.HasExited) { Stop-Process -Id $api.Id -Force }
    sqlcmd -S localhost -E -Q "IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = 'yracp') DROP EVENT SESSION yracp ON SERVER" | Out-Null
}

# 5. Metrics after the Api is stopped (values snapshot first; XE parsing can take long).
& (Join-Path $PSScriptRoot 'yr-metrics.ps1') -Tag $Tag -Started $runStarted -Parent $runParent -Wall $runWall -MaxRunning $runMax -Out $Out -SkipXe
