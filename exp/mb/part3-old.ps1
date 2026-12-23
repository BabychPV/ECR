param([string[]]$Modes=@('Quartz','Database'),[int]$Rounds=3,[string]$Stop='19:18')
$ErrorActionPreference='Continue'; $d='C:\Users\Babyc\AppData\Local\Temp\claude\s\104132221168\scratchpad'; $log='C:\ecr-wt\tb-out\yr\part3.log'
function L($t){ $l="$(Get-Date -Format HH:mm:ss) $t"; Add-Content $log $l; $l }
$bak='I:\EcrData\Yr1222\yr-upgraded.bak'; $db='EcrScratch_yr1222'
sqlcmd -S localhost -E -b -Q "ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [$db] FROM DISK=N'$bak' WITH REPLACE; ALTER DATABASE [$db] SET MULTI_USER;" | Out-Null; L "restore rc $LASTEXITCODE"
foreach ($m in $Modes) { for ($r=1;$r -le $Rounds;$r++) { $pair = if ($r % 2) { 'mb-main','mb-1431' } else { 'mb-1431','mb-main' }
  foreach ($w in $pair) {
    if ((Get-Date) -ge [datetime]::Today.Add([timespan]$Stop)) { L "stop before $m $w $r"; return }
    $hw=[Diagnostics.Stopwatch]::StartNew(); try { $null=Invoke-WebRequest http://localhost:5094/health/ready -UseBasicParsing -TimeoutSec 10 } catch { L "live $($_.Exception.Message)" }; if ($hw.ElapsedMilliseconds -gt 2000) { L "live slow $($hw.ElapsedMilliseconds) ms, pause"; Start-Sleep 60 }
    Remove-Item "$d\api\mypids.txt" -EA SilentlyContinue
    Start-Process powershell -ArgumentList "-NoProfile -File `"$d\start-api.ps1`" -Wt $w -Mode $m -Database $db" -WindowStyle Hidden -Wait:$false
    for ($i=0;$i -lt 120 -and -not (Test-Path "$d\api\mypids.txt");$i++) { Start-Sleep 1 }; Start-Sleep 1
    $apiPid=[int](Get-Content "$d\api\mypids.txt" -Raw).Trim(); $c=(Get-CimInstance Win32_Process -Filter "ProcessId=$apiPid").CommandLine
    if ($c -notlike "*G:\ecr-wt\$w\*") { L "wrong api $apiPid $c"; continue }
    Start-Sleep 25; L "$m $w round $r api $apiPid"
    & powershell -NoProfile -File "$d\press.ps1" -Label "yr-$m-$w-$r" -Database $db -Doc 96 -PeriodKey 202601 -Full true -Repeat 2 -ChecksumDocs 96,98 -NoQuiet -JobTimeoutMin 4 2>&1 | Select-String 'run |MEDIAN|HTTP|ERR|rror' | % { L "   $_" }
    if ((Get-CimInstance Win32_Process -Filter "ProcessId=$apiPid").CommandLine -like "*G:\ecr-wt\$w\*") { Stop-Process -Id $apiPid -Force }; Start-Sleep 2 } } }
L 'part 3 done'
