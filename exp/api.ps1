param([string]$Do='start',[int]$Port=5877,[string]$Out='C:\ecr-wt\tb-out\ew',[string]$Later='',[string]$Bin='G:\ecr-wt\queue-1\src\Ecr.Api\bin\Release\net10.0')
New-Item -ItemType Directory -Force $Out | Out-Null
$pidFile = "$Out\api.pid"
if ($Do -eq 'stop') { if (Test-Path $pidFile) { $p=[int](Get-Content $pidFile); $x=Get-CimInstance Win32_Process -Filter "ProcessId=$p"; if ($x -and $x.CommandLine -like '*Ecr.Api.dll*') { Stop-Process -Id $p -Force; "stopped $p" }; Remove-Item $pidFile }; return }
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;" + $env:PATH
$env:ECR_ConnectionStrings__Ecr = 'Server=localhost;Database=EcrScratch_yr1222;Trusted_Connection=True;TrustServerCertificate=True'
$env:ECR_Auth__DataProtection__AllowUnprotectedKeys='true'; $env:ECR_Auth__Negotiate__AllowNtlm='true'; $env:ECR_Auth__RequireHttps='false'
$env:ECR_Jobs__Queue__Mode='Database'; if ($Later) { $env:ECR_Jobs__Recalculation__LaterMonthsWithoutReadChanges=$Later }; $env:ECR_Jobs__Recalculation__Executor='InProcess'; $env:ECR_Jobs__NightlyRecalculation__Enabled='false'; $env:ASPNETCORE_URLS="http://localhost:$Port"
$a=Start-Process dotnet -ArgumentList "$bin\Ecr.Api.dll" -WorkingDirectory $bin -RedirectStandardOutput "$Out\api.log" -RedirectStandardError "$Out\api.err" -WindowStyle Hidden -PassThru
$a.Id | Set-Content $pidFile
for ($i=0;$i -lt 120;$i++) { Start-Sleep 2; try { if ((Invoke-WebRequest "http://localhost:$Port/health/ready" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { "ready pid $($a.Id)"; Start-Sleep 20; return } } catch {} }
throw 'api not ready'
