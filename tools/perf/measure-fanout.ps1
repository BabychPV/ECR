<#
  tools/perf/measure-fanout.ps1 — load harness for template batch recalculation (integ-recalc-template-batch, AC-P).

  Measures ONE project recalculation (fan-out to every document of the project) on a scratch database:
  wall time until every child job is terminal, job count/states, SQL round trips, SQL duration/CPU and logical reads
  of the application (Extended Events on the database, SQLCMD excluded).

  ⛔ Scratch databases only (EcrScratch_*). Starts its own Ecr.Api (Release build of -Root) on -Port and stops it by PID.

  Example:
    pwsh tools\perf\measure-fanout.ps1 -Root G:\ecr-wt\template-batch -Db EcrScratch_tb -ProjectId 1 -Tag base200
#>
param(
    [Parameter(Mandatory)] [string] $Root,
    [Parameter(Mandatory)] [string] $Db,
    [Parameter(Mandatory)] [int] $ProjectId,
    [int] $PeriodKey = 0,
    [int] $Port = 5876,
    [string] $Tag = 'run',
    [string] $Out = 'C:\ecr-wt\tb-out',
    [int] $TimeoutMinutes = 240)

$ErrorActionPreference = 'Stop'
if ($Db -notlike 'EcrScratch_*') { throw "measure-fanout runs only on a scratch database (EcrScratch_*), not '$Db'." }
New-Item -ItemType Directory -Force $Out, "$Out\xe" | Out-Null

function Invoke-Sql([string] $Query, [string] $Database = $Db) {
    $r = sqlcmd -S localhost -E -d $Database -b -h -1 -W -s '|' -Q "SET NOCOUNT ON; $Query"
    if ($LASTEXITCODE -ne 0) { throw "sqlcmd failed: $Query`n$r" }
    return $r | Where-Object { $_.Trim() }
}

# 1. API (worker mode, queue in the database).
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;" + $env:PATH
$env:ECR_ConnectionStrings__Ecr = "Server=localhost;Database=$Db;Trusted_Connection=True;TrustServerCertificate=True"
$env:ECR_Auth__DataProtection__AllowUnprotectedKeys = 'true'
$env:ECR_Auth__Negotiate__AllowNtlm = 'true'
$env:ECR_Auth__RequireHttps = 'false'
$env:ECR_Jobs__Queue__Mode = 'Database'
$env:ECR_Jobs__Recalculation__Executor = 'Worker'
$env:ASPNETCORE_URLS = "http://localhost:$Port"
$bin = Join-Path $Root 'src\Ecr.Api\bin\Release\net10.0'
$api = Start-Process dotnet -ArgumentList (Join-Path $bin 'Ecr.Api.dll') -WorkingDirectory $bin `
    -RedirectStandardOutput "$Out\api-$Tag.log" -RedirectStandardError "$Out\api-$Tag.err" -WindowStyle Hidden -PassThru
try {
    $base = "http://localhost:$Port"
    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep 2
        try { if ((Invoke-WebRequest "$base/health/ready" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { break } } catch {}
    }
    Start-Sleep 15

    $sess = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $null = Invoke-WebRequest "$base/api/v1/login/windows" -Method Post -UseDefaultCredentials -AllowUnencryptedAuthentication -WebSession $sess -UseBasicParsing
    $csrf = ($sess.Cookies.GetCookies($base) | Where-Object Name -like '*csrf*' | Select-Object -First 1).Value
    $headers = @{}
    if ($csrf) { $headers['X-CSRF-TOKEN'] = $csrf; $headers['X-XSRF-TOKEN'] = $csrf }

    # 2. XE session on this database only.
    Remove-Item "$Out\xe\$Tag*.xel" -ErrorAction SilentlyContinue
    sqlcmd -S localhost -E -b -Q @"
IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = 'tbperf') DROP EVENT SESSION tbperf ON SERVER;
CREATE EVENT SESSION tbperf ON SERVER
ADD EVENT sqlserver.rpc_completed (WHERE sqlserver.database_name = N'$Db' AND sqlserver.client_app_name <> N'SQLCMD'),
ADD EVENT sqlserver.sql_batch_completed (WHERE sqlserver.database_name = N'$Db' AND sqlserver.client_app_name <> N'SQLCMD')
ADD TARGET package0.event_file (SET filename = N'$Out\xe\$Tag.xel', max_file_size = 1024, max_rollover_files = 50)
WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, EVENT_RETENTION_MODE = ALLOW_SINGLE_EVENT_LOSS);
ALTER EVENT SESSION tbperf ON SERVER STATE = START;
"@ | Out-Null

    # 3. Project recalculation.
    $body = if ($PeriodKey -gt 0) { @{ periodKey = $PeriodKey } } else { @{ periodKey = $null } }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $r = Invoke-RestMethod "$base/api/v1/projects/$ProjectId/recalculate" -Method Post -Body ($body | ConvertTo-Json) `
        -ContentType 'application/json' -WebSession $sess -Headers $headers
    $parent = $r.jobId
    if (-not $parent) { throw "No job: $($r | ConvertTo-Json -Compress)" }
    $parentSql = $parent.Replace("'", "''")

    # 4. Wait: parent terminal, then every child (fan-out children carry FanOutParentJobId) and every job they chained.
    $started = (Invoke-Sql "SELECT CONVERT(varchar(30), SYSUTCDATETIME(), 126)")
    do {
        Start-Sleep 5
        $live = [int](Invoke-Sql "SELECT COUNT(*) FROM itg.JobProgress WHERE JobCode LIKE '%Recalc%' AND State IN ('Queued','Running')")
        $children = [int](Invoke-Sql "SELECT COUNT(*) FROM itg.JobProgress WHERE FanOutParentJobId = '$parentSql'")
    } while (($live -gt 0 -or $children -eq 0) -and $sw.Elapsed.TotalMinutes -lt $TimeoutMinutes)
    $wall = [math]::Round($sw.Elapsed.TotalSeconds, 1)

    Start-Sleep 3
    sqlcmd -S localhost -E -Q "ALTER EVENT SESSION tbperf ON SERVER STATE = STOP" | Out-Null

    $states = Invoke-Sql "SELECT State + '=' + CAST(COUNT(*) AS varchar(10)) FROM itg.JobProgress WHERE FanOutParentJobId = '$parentSql' GROUP BY State"
    $runs = Invoke-Sql "SELECT COUNT(*) FROM itg.JobRunHistory WHERE JobCode LIKE '%Recalc%' AND StartedAt >= '$started'"
    $xe = Invoke-Sql @"
WITH x AS (SELECT CAST(event_data AS xml) d FROM sys.fn_xe_file_target_read_file(N'$Out\xe\$Tag*.xel', NULL, NULL, NULL))
SELECT CONCAT(COUNT(*), '|', SUM(d.value('(event/data[@name="duration"]/value)[1]','bigint'))/1000, '|',
              SUM(d.value('(event/data[@name="cpu_time"]/value)[1]','bigint'))/1000, '|',
              SUM(d.value('(event/data[@name="logical_reads"]/value)[1]','bigint'))) FROM x
"@ 'master'
    $p = ($xe -join '').Split('|')
    $line = "$Tag project=$ProjectId parent=$parent wall_s=$wall children=[$($states -join ',')] job_runs_after_start=$runs roundtrips=$($p[0]) sql_ms=$($p[1]) sql_cpu_ms=$($p[2]) reads=$($p[3])"
    $line | Tee-Object -Append "$Out\results.txt"
}
finally {
    if (-not $api.HasExited) { Stop-Process -Id $api.Id -Force }
}
