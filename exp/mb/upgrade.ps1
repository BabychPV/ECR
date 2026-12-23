# upgrade EcrScratch_yr1222 to d3077119e with prebuilt output, then back it up
$ErrorActionPreference='Stop'; $Db='EcrScratch_yr1222'; $w='G:\ecr-wt\mb-main'; $sql="$w\src\Ecr.Infrastructure\Sql"
if (-not (Test-Path $sql)) { $sql = (Get-ChildItem $w\src -Recurse -Directory -Filter Sql | ? { Test-Path "$($_.FullName)\01-filegroups.sql" } | select -First 1).FullName }
$src = Get-Content "$w\tools\setup-dev-db.ps1" -Raw
$list = [regex]::Match($src,'(?s)\$scripts = @\((.*?)\)').Groups[1].Value -split "`n" | % { $_.Trim().Trim("'") } | ? { $_ }
foreach ($n in $list) { $f = if ($n -eq '<migration>') { "$w\migration.sql" } else { "$sql\$n" }
  $o = & sqlcmd -S localhost -E -I -b -f 65001 -d $Db -i $f 2>&1; if ($LASTEXITCODE -ne 0) { $o | select -Last 8; throw "failed: $n" }; "ok $n" }
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;" + $env:PATH
$env:ECR_ConnectionStrings__Ecr = "Server=localhost;Database=$Db;Trusted_Connection=True;TrustServerCertificate=True"
$env:ECR_Auth__DataProtection__AllowUnprotectedKeys='true'; $env:ECR_Auth__RequireHttps='false'; $env:ECR_Jobs__Queue__Mode='Database'; $env:ECR_Jobs__NightlyRecalculation__Enabled='false'; $env:ECR_Jobs__Recalculation__Executor='InProcess'
$env:ASPNETCORE_URLS='http://localhost:5877'; $bin="$w\src\Ecr.Api\bin\Release\net10.0"
$p = Start-Process dotnet -ArgumentList "$bin\Ecr.Api.dll" -WorkingDirectory $bin -RedirectStandardOutput C:\ecr-wt\tb-out\yr\api-upgrade.log -RedirectStandardError C:\ecr-wt\tb-out\yr\api-upgrade.err -WindowStyle Hidden -PassThru
try { $ok=$false; for ($i=0;$i -lt 120;$i++) { Start-Sleep 2; if ($p.HasExited) { throw 'api exited' }; try { if ((Invoke-WebRequest http://localhost:5877/health/ready -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { $ok=$true; break } } catch {} }; "ready $ok after $($i*2) s"; if (-not $ok) { throw 'not ready' }
  Start-Sleep 25 } finally { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
Start-Sleep 2; & sqlcmd -S localhost -E -b -Q "BACKUP DATABASE [$Db] TO DISK=N'I:\EcrData\Yr1222\yr-upgraded.bak' WITH COPY_ONLY, COMPRESSION, INIT" | select -Last 1
& sqlcmd -S localhost -E -d $Db -W -Q "set nocount on; select top 3 MigrationId from dbo.__EFMigrationsHistory order by 1 desc; select SourceState,count(*) from cfg.Template group by SourceState"
