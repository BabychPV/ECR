# PROBE, never merge: part 3 of the API tests in the CI way (three shards), a sampler beside it. Output: the job log only.
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$env:ECR_API_PARALLEL = '3'
$env:SQLCMDPASSWORD = $env:ECR_SQL_PASSWORD
$logs = Join-Path $root 'tests/Ecr.Api.Tests/TestResults/shards'
& pwsh -File (Join-Path $PSScriptRoot 'verify-all.ps1') -SkipClient -Only 'Складання' -BuildProject 'tests/Ecr.Api.Tests' -SqlServer 'localhost,1433' -SqlLogin sa
if ($LASTEXITCODE -ne 0) { exit 1 }
docker cp (Join-Path $PSScriptRoot 'probe-api3.sql') ecr-mssql:/tmp/probe.sql
$begin = Get-Date
$run = Start-Process pwsh -PassThru -NoNewWindow -RedirectStandardOutput /tmp/verify.log -RedirectStandardError /tmp/verify.err -ArgumentList @(
    '-File', (Join-Path $PSScriptRoot 'verify-all.ps1'), '-SkipClient', '-Only', '"Тести API (частина 3)"', '-SqlServer', 'localhost,1433', '-SqlLogin', 'sa')
$null = $run.Handle
$n = 0
while (-not $run.HasExited -and ((Get-Date) - $begin).TotalMinutes -lt 16.5) {
    Start-Sleep -Seconds 10
    $n++
    Write-Host ("##S {0} t={1:n0}s {2:HH:mm:ss}" -f $n, ((Get-Date) - $begin).TotalSeconds, (Get-Date).ToUniversalTime())
    & docker exec -e SQLCMDPASSWORD ecr-mssql /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -W -s '|' -w 700 -l 8 -t 9 -i /tmp/probe.sql | Where-Object { $_ -and $_ -notmatch '^[-|]+$' }
    & bash -c 'free -m | sed -n 2,3p; cat /proc/loadavg; grep -h some /proc/pressure/memory /proc/pressure/cpu /proc/pressure/io; ps -eo pid,rss,pcpu,comm --sort=-rss | head -8 | while read p r c n; do s=$(tr "\0" "\n" < /proc/$p/environ 2>/dev/null | grep ^ECR_TEST_SHARD= | cut -d= -f2); echo "P $p rss=$r cpu=$c $n shard=$s"; done'
    foreach ($f in Get-ChildItem $logs -Filter 'shard-*.log' -ErrorAction SilentlyContinue) {
        $done = @(Select-String -Path $f.FullName -Pattern '^\s+(Passed|Failed) ')
        if ($done.Count) { Write-Host ("T {0} {1} {2}" -f $f.BaseName, $done.Count, $done[-1].Line.Trim().Replace('Ecr.Api.Tests.', '')) }
    }
}
Write-Host "##END exited=$($run.HasExited)"
Get-Content /tmp/verify.log -TotalCount 12 -ErrorAction SilentlyContinue
if (-not $run.HasExited) { $run.Kill($true) }
foreach ($f in Get-ChildItem $logs -Filter 'shard-*.log' -ErrorAction SilentlyContinue) {
    Write-Host "##LOG $($f.BaseName)"
    Select-String -Path $f.FullName -Pattern '^\s+(Passed|Failed) ' | ForEach-Object { Write-Host $_.Line }
}
exit 0
