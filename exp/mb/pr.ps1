param([string]$Plan='Database:mb-main,mb-1468,mb-1431:3',[string]$Dump='',[string]$Stop='19:18',[int]$Port=5877,[switch]$NoRestore)
$ErrorActionPreference='Stop'; $db='EcrScratch_yr1222'; $bak='I:\EcrData\Yr1222\yr-upgraded.bak'; $csv='C:\ecr-wt\tb-out\yr\pr.csv'
function L($t){ "$(Get-Date -Format HH:mm:ss) $t" }
function Sq([string]$q){ $o=@(& sqlcmd -S localhost -E -I -b -h -1 -W -s '|' -d $db -Q "SET NOCOUNT ON; $q" 2>&1); if ($LASTEXITCODE){ throw "sql $($o -join ' ')" }; ,@($o|%{"$_".Trim()}|?{$_}) }
function Idle([int]$sec){ for($i=0;$i -lt $sec;$i+=2){ $n=[int](Sq "SELECT COUNT(*) FROM itg.JobProgress WITH (NOLOCK) WHERE State IN ('Queued','Running') AND AvailableAt<=DATEADD(minute,1,SYSUTCDATETIME())")[0]; if($n -eq 0){return $i}; Start-Sleep 2 }; L "still $n jobs after $sec s" | Out-Host; -1 }
# two input states of document 96: A = stored values, B = every entered non-zero number x 1.25 (month filter optional); rows are touched as an edit does
function SetState([string]$s,[string]$where='1=1'){ $f= if($s -eq 'B'){'o.V*1.25'}else{'o.V'}
  Sq "UPDATE c SET ValueNumeric=CAST($f AS decimal(34,16)) FROM doc.CellValue c JOIN dbo.yr_inputs o ON o.P=c.PeriodKey AND o.R=c.TableRowId AND o.C=c.ColumnDefId WHERE $($where -replace 'P=','o.P='); UPDATE r SET ModifiedAt=SYSUTCDATETIME() FROM doc.TableRow r JOIN (SELECT DISTINCT P,R FROM dbo.yr_inputs WHERE $where) o ON o.P=r.PeriodKey AND o.R=r.Id" | Out-Null }
$sumSql='H:\ECR\.sync-local\ready\recalc-atomic-acp-acd\checksums.sql'
function Sum { $o=@(& sqlcmd -S localhost -E -I -b -h -1 -W -s '|' -d $db -v DocumentId=96 -i $sumSql 2>&1|%{"$_".Trim()}|?{$_ -match '^\d+\|'}|%{($_ -split '\|')[0..5] -join '|'}); $t=$o -join ';'; $h=[BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($t))).Replace('-','').Substring(0,10); "$h/$($o.Count)" }
function SrvCpu { [double](Sq "SELECT SUM(total_cpu_usage_ms) FROM sys.dm_resource_governor_workload_groups")[0] }
if (-not $NoRestore) { & sqlcmd -S localhost -E -b -Q "ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [$db] FROM DISK=N'$bak' WITH REPLACE; ALTER DATABASE [$db] SET MULTI_USER" | Out-Null; if($LASTEXITCODE){throw 'restore'}
  Sq "SELECT ti.PeriodKey P,c.TableRowId R,c.ColumnDefId C,c.ValueNumeric V INTO dbo.yr_inputs FROM doc.TableInstance ti JOIN doc.TableRow r ON r.PeriodKey=ti.PeriodKey AND r.TableInstanceId=ti.Id AND r.IsDeleted=0 JOIN doc.CellValue c ON c.PeriodKey=r.PeriodKey AND c.TableRowId=r.Id WHERE ti.DocumentId=96 AND c.IsCalculated=0 AND c.ValueNumeric<>0" | Out-Null
  if(-not (Test-Path $csv)){'time,mode,build,round,kind,state,ms,accept_ms,sqlcpu_ms,jobstate,checksum' | Set-Content $csv } }
L "inputs $((Sq 'SELECT COUNT(*) FROM dbo.yr_inputs')[0])"
Add-Type -AssemblyName System.Net.Http; $dn="$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
$env:ECR_ConnectionStrings__Ecr="Server=localhost;Database=$db;Trusted_Connection=True;TrustServerCertificate=True"; $env:ASPNETCORE_URLS="http://localhost:$Port"; $env:ECR_Auth__RequireHttps='false'; $env:ECR_Auth__DataProtection__AllowUnprotectedKeys='true'; $env:ECR_Auth__Negotiate__AllowNtlm='true'; $env:ECR_Jobs__Recalculation__Executor='InProcess'; $env:ECR_Jobs__NightlyRecalculation__Enabled='false'
foreach ($part in $Plan -split ';') { $mode,$b,$n=$part -split ':'; $builds=$b -split ','
 for ($r=1;$r -le [int]$n;$r++) { $k=($r-1)%$builds.Count; $order=@($builds[$k..($builds.Count-1)])+@(if($k){$builds[0..($k-1)]})
  foreach ($w in $order) {
   if ((Get-Date) -ge [datetime]::Today.Add([timespan]$Stop)) { L "stop before $mode $w $r"; return }
   $h=[Diagnostics.Stopwatch]::StartNew(); try{ $null=Invoke-WebRequest http://localhost:5094/health/ready -UseBasicParsing -TimeoutSec 10 }catch{ L "live: $($_.Exception.Message)" }; if($h.ElapsedMilliseconds -gt 2000){ L "LIVE SLOW $($h.ElapsedMilliseconds) ms, pause 60 s"; Start-Sleep 60 }
   $env:ECR_Jobs__Queue__Mode=$mode; $bin="G:\ecr-wt\$w\src\Ecr.Api\bin\Release\net10.0"
   $api=Start-Process $dn -ArgumentList "$bin\Ecr.Api.dll" -WorkingDirectory $bin -RedirectStandardOutput "C:\ecr-wt\tb-out\yr\pr-$mode-$w-$r.log" -RedirectStandardError "C:\ecr-wt\tb-out\yr\pr-$mode-$w-$r.err" -WindowStyle Hidden -PassThru
   try {
    $ok=$false; for($i=0;$i -lt 120;$i++){ Start-Sleep 1; if($api.HasExited){throw 'api exited'}; try{ if((Invoke-WebRequest "http://localhost:$Port/health/ready" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200){$ok=$true;break} }catch{} }; if(-not $ok){throw 'not ready'}
    Start-Sleep 12; $null=Idle 60
    $jar=New-Object Net.CookieContainer; $hd=New-Object Net.Http.HttpClientHandler; $hd.UseDefaultCredentials=$true; $hd.CookieContainer=$jar; $http=New-Object Net.Http.HttpClient($hd); $http.Timeout=[TimeSpan]::FromMinutes(5)
    $lg=$http.PostAsync("http://localhost:$Port/api/v1/login/windows",(New-Object Net.Http.StringContent('',[Text.Encoding]::UTF8,'application/json'))).Result; if([int]$lg.StatusCode -ne 200){throw "login $([int]$lg.StatusCode)"}
    foreach($c in @($jar.GetCookies([Uri]'https://localhost/'))){ if($c.Secure){ $cp=New-Object Net.Cookie($c.Name,$c.Value,$c.Path,$c.Domain); $cp.HttpOnly=$c.HttpOnly; $cp.Secure=$false; $jar.Add($cp) } }
    function Press([string]$kind,[string]$state,[int]$period,[bool]$full){ $c0=SrvCpu; $sw=[Diagnostics.Stopwatch]::StartNew(); $body='{"periodKey":'+$period+',"sheetDefId":null,"full":'+"$full".ToLower()+'}'
      for($t=0;$t -lt 8;$t++){ $rs=$http.PostAsync("http://localhost:$Port/api/v1/documents/96/recalculate",(New-Object Net.Http.StringContent($body,[Text.Encoding]::UTF8,'application/json'))).Result; if([int]$rs.StatusCode -ne 429){break}; Start-Sleep 10; $sw.Restart() }
      $acc=$sw.ElapsedMilliseconds; $j=$rs.Content.ReadAsStringAsync().Result; $st="HTTP $([int]$rs.StatusCode)"; try{$id=($j|ConvertFrom-Json).jobId}catch{$id=$null}
      if($id){ while($sw.Elapsed.TotalSeconds -lt 240){ $s=($http.GetStringAsync("http://localhost:$Port/api/v1/jobs/"+[uri]::EscapeDataString($id)).Result|ConvertFrom-Json).state; if($s -in 'Succeeded','SucceededWithErrors','Failed','Cancelled','Dead'){$st=$s;break}; Start-Sleep -Milliseconds 100 } } else { $st+=" $($j.Substring(0,[math]::Min(160,$j.Length)))" }
      $ms=$sw.ElapsedMilliseconds; $null=Idle 90; $c1=SrvCpu; $sum=Sum; L "$mode $w r$r $kind $state $ms ms (accept $acc) sqlcpu $([int]($c1-$c0)) $st $sum"|Out-Host; "$(Get-Date -Format HH:mm:ss),$mode,$w,$r,$kind,$state,$ms,$acc,$([int]($c1-$c0)),$($st -replace ',',' '),$sum"|Add-Content $csv }
    if($Dump){ Press "dump-$Dump" 'A' 202601 $true
      & sqlcmd -S localhost -E -d $db -y 0 -Q "set nocount on; select concat(DocumentId,'|',PeriodKey,'|',Id,'|',convert(varchar(23),StartedAt,121),'|',SourceStateJson) from calc.CalculationRun with (nolock) where Status='Current' and DocumentId=96 and PeriodKey is not null order by PeriodKey" | Set-Content "C:\ecr-wt\tb-out\yr\sourcestate-press-$Dump.txt" -Encoding utf8; continue }
    SetState 'A'; Press 'warm' 'A' 202601 $true
    SetState 'B'; Press 'year' 'B' 202601 $true
    SetState 'A'; Press 'year' 'A' 202601 $true
    SetState 'B' 'P=202606'; Press 'month' 'B06' 202606 $false
    SetState 'A' 'P=202606'; Press 'month' 'A' 202606 $false
   } catch { L "ERR $mode $w $r $($_.Exception.Message)" } finally { if(-not $api.HasExited){ Stop-Process -Id $api.Id -Force }; Start-Sleep 2 } } } }
L "plan complete: $Plan"
if($Plan -like 'Database:*1468*'){ & $PSCommandPath -Plan 'Database:mb-main:1' -Dump 'main'; & $PSCommandPath -Plan 'Database:mb-1477:1' -Dump 'p1477'; & $PSCommandPath -Plan 'Quartz:mb-main,mb-1431:3'; L 'measurement complete' }
