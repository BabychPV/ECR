# restore the copy, let the new version finish its report-view job, back up again
$ErrorActionPreference='Stop'; $Db='EcrScratch_yr1222'; $w='G:\ecr-wt\mb-main'; $bak='I:\EcrData\Yr1222\yr-upgraded.bak'
& sqlcmd -S localhost -E -b -Q "ALTER DATABASE [$Db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [$Db] FROM DISK=N'$bak' WITH REPLACE; ALTER DATABASE [$Db] SET MULTI_USER" | Out-Null; if ($LASTEXITCODE) { throw 'restore' }
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;" + $env:PATH
$env:ECR_ConnectionStrings__Ecr = "Server=localhost;Database=$Db;Trusted_Connection=True;TrustServerCertificate=True"
$env:ECR_Auth__DataProtection__AllowUnprotectedKeys='true'; $env:ECR_Auth__RequireHttps='false'; $env:ECR_Jobs__Queue__Mode='Database'; $env:ECR_Jobs__NightlyRecalculation__Enabled='false'; $env:ECR_Jobs__Recalculation__Executor='InProcess'; $env:ASPNETCORE_URLS='http://localhost:5877'; $bin="$w\src\Ecr.Api\bin\Release\net10.0"
$p = Start-Process dotnet -ArgumentList "$bin\Ecr.Api.dll" -WorkingDirectory $bin -RedirectStandardOutput C:\ecr-wt\tb-out\yr\api-views.log -RedirectStandardError C:\ecr-wt\tb-out\yr\api-views.err -WindowStyle Hidden -PassThru
$ok=$false; $t=Get-Date
try { Start-Sleep 45; while (((Get-Date)-$t).TotalMinutes -lt 40) { if ($p.HasExited) { throw 'api exited' }
    $n = (& sqlcmd -S localhost -E -d $Db -h -1 -W -Q "set nocount on; select count(*) from itg.JobProgress with (nolock) where State in ('Queued','Running') and AvailableAt<'9000-01-01' and AvailableAt<=dateadd(minute,1,sysutcdatetime())" | Out-String).Trim()
    if ($n -eq '0') { $ok=$true; break }; Start-Sleep 10 } ; "jobs idle $ok after $([int]((Get-Date)-$t).TotalSeconds) s, left $n"; Start-Sleep 10 } finally { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
if (-not $ok) { throw 'views not finished' }
Start-Sleep 2; & sqlcmd -S localhost -E -b -Q "BACKUP DATABASE [$Db] TO DISK=N'$bak' WITH COPY_ONLY, COMPRESSION, INIT" | select -Last 1; if ($LASTEXITCODE) { throw 'backup' }
