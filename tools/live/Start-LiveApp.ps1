# tools/live/Start-LiveApp.ps1 - starts one published ECR build (API + optional web) with the live environment.
# Launched DETACHED by tools/live/Start-LiveDetached.ps1 (WMI Win32_Process Create: parent WmiPrvSE, so the app
# survives the desktop session) from tools/live/Deploy-Live.ps1 (steps Start and -Rollback). Generalised from the
# b68 toolkit start script (b68L-live-start.ps1): the same environment and the same refusals, no bNN names.
# Writes OK / FAIL into -ExitFile (Start-LiveDetached waits for it) and the pids into -PidsFile.
#  Live : -AppDir F:\ecr-backup\land-ui\app-<h9> -Database EcrLandUi -ApiPort 5094 -WebPort 6094 -QueueMode Database
#  Copy : -AppDir <copy root>\app-<h9> -Database EcrReh_x -ApiPort 529x -WebPort 0 -QueueMode InProcess -Copy
param(
    [Parameter(Mandatory)][string]$AppDir,
    [Parameter(Mandatory)][string]$ExpectHash,
    [Parameter(Mandatory)][string]$Database,
    [string]$Server = 'localhost',
    [Parameter(Mandatory)][int]$ApiPort,
    [int]$WebPort = 0,
    [Parameter(Mandatory)][string]$PidsFile,
    [Parameter(Mandatory)][string]$LogDir,
    [Parameter(Mandatory)][string]$ExitFile,
    [string]$ApiLogDir = '',
    [string]$KeyDir = '',
    [ValidateSet('Database', 'InProcess')][string]$QueueMode = 'Database',
    [string]$LiveEnvFile = 'F:\ecr-backup\land-ui\live-env.json',
    [string]$ServeWeb = 'F:\ecr-backup\land-ui\serve-web.mjs',
    [string]$Label = '',
    [switch]$Copy,
    # Only Deploy-Live passes it, when EcrWorker failed to start: people get the stand, jobs wait in the database.
    [switch]$WithoutWorker,
    [switch]$DryRun)
$ErrorActionPreference = 'Stop'
$ProtectedDatabases = @('ECR', 'FLERT', 'EcrLegacyProd')
if (-not $DryRun) { New-Item -ItemType Directory -Force $LogDir | Out-Null }
function W([string]$m) { if ($DryRun) { Write-Host "DRYRUN $m"; return }; Add-Content (Join-Path $LogDir 'start-live.txt') "$((Get-Date).ToString('yyyy-MM-dd HH:mm:ss')) $m" -Encoding utf8 }
try {
    if ($ProtectedDatabases -contains $Database) { throw "REFUSED: database $Database" }
    if ($Copy -and ($Database -ieq 'EcrLandUi' -or $ApiPort -eq 5094 -or $WebPort -eq 6094)) { throw 'REFUSED: -Copy never uses EcrLandUi / 5094 / 6094' }
    if (-not $Copy -and ($Database -cne 'EcrLandUi' -or $ApiPort -ne 5094 -or $WebPort -ne 6094)) { throw 'REFUSED: live = EcrLandUi on 5094 + web 6094' }
    foreach ($port in @($ApiPort, $WebPort) | Where-Object { $_ -gt 0 }) { if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { throw "REFUSED: port $port busy" } else { W "port $port free" } }
    $dn = @(@($env:ECR_DOTNET_EXE) + @(Get-ChildItem "$env:LOCALAPPDATA\Packages" -Directory -Filter 'Claude_*' -ErrorAction SilentlyContinue | ForEach-Object { Join-Path $_.FullName 'LocalCache\Local\Microsoft\dotnet\dotnet.exe' }) + @("$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe", "$env:ProgramFiles\dotnet\dotnet.exe")) |
        Where-Object { $_ -and [IO.File]::Exists($_) } | Select-Object -First 1
    if (-not $dn) { throw 'dotnet not found' }
    $need = @("$AppDir\api\Ecr.Api.dll"); if ($WebPort -gt 0) { $need += "$AppDir\web\index.html", $ServeWeb }
    foreach ($p in $need) { if (-not [IO.File]::Exists($p)) { if ($DryRun) { W "MISSING (a real start would throw) $p" } else { throw "missing $p" } } }
    $ver = if ([IO.File]::Exists("$AppDir\api\Ecr.Api.dll")) { (Get-Item "$AppDir\api\Ecr.Api.dll").VersionInfo.ProductVersion } else { 'n/a' }
    if (-not $DryRun -and $ver -notlike "*$ExpectHash*") { throw "ProductVersion $ver does not contain $ExpectHash" }
    $node = if ($WebPort -gt 0) { (Get-Command node).Source } else { '' }
    W "dotnet $dn ; node $node ; ProductVersion $ver"
    $env:ECR_ConnectionStrings__Ecr = "Server=$Server;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True"
    $env:ECR_Bootstrap__Password = 'unused-after-first-start-Aa1'
    $env:ASPNETCORE_URLS = "http://localhost:$ApiPort"
    foreach ($k in 'ECR_Startup__SeedOnly', 'Startup__SeedOnly') { Remove-Item "Env:$k" -ErrorAction SilentlyContinue }
    $env:ECR_Auth__RequireHttps = 'false'
    $env:ECR_Auth__DataProtection__AllowUnprotectedKeys = 'true'
    foreach ($k in 'ECR_Retention__SubmissionSnapshots__DeleteEnabled', 'Retention__SubmissionSnapshots__DeleteEnabled') { $v = [Environment]::GetEnvironmentVariable($k); if ($v -and $v -match '^(?i)true$') { throw "$k=true is forbidden" }; Remove-Item "Env:$k" -ErrorAction SilentlyContinue }
    Remove-Item 'Env:Collection__MonthColumnRouting' -ErrorAction SilentlyContinue
    $env:ECR_Collection__MonthColumnRouting = 'true'
    foreach ($n in 'Enabled', 'DeleteEnabled', 'MaxBatchesPerRun', 'RebuildAfter') { Remove-Item "Env:ECR_Calculations__SupersededPurge__$n" -ErrorAction SilentlyContinue; Remove-Item "Env:Calculations__SupersededPurge__$n" -ErrorAction SilentlyContinue }
    $env:ECR_Calculations__SupersededPurge__Enabled = 'true'; $env:ECR_Calculations__SupersededPurge__DeleteEnabled = 'true'; $env:ECR_Calculations__SupersededPurge__RebuildAfter = 'false'
    foreach ($k in 'ECR_Documents__VersionMigration__FromMonthEnabled', 'Documents__VersionMigration__FromMonthEnabled') { Remove-Item "Env:$k" -ErrorAction SilentlyContinue }
    $asj = if ([IO.File]::Exists("$AppDir\api\appsettings.json")) { Get-Content "$AppDir\api\appsettings.json" -Raw | ConvertFrom-Json } else { $null }
    if ($asj -and $asj.Documents -and $asj.Documents.VersionMigration -and $asj.Documents.VersionMigration.FromMonthEnabled -eq $true) { throw 'REFUSED: appsettings FromMonthEnabled = true (env only)' }
    $env:ECR_Documents__VersionMigration__FromMonthEnabled = 'true'
    foreach ($k in 'ECR_Calculations__Hse400CompositionFromDocument', 'Calculations__Hse400CompositionFromDocument', 'ECR_Calculations__Hse400RecalculateLandDependents', 'Calculations__Hse400RecalculateLandDependents') { Remove-Item "Env:$k" -ErrorAction SilentlyContinue }
    # Live runs the production queue since 10.12 20:36 (queue window): QueueMode Database + EcrWorker service. The copy has no service: in-process queue.
    foreach ($k in 'Jobs__Queue__Mode', 'Jobs__Recalculation__Executor') { Remove-Item "Env:$k" -ErrorAction SilentlyContinue; Remove-Item "Env:ECR_$k" -ErrorAction SilentlyContinue }
    if ($QueueMode -eq 'Database') {
        if (-not (Get-Service EcrWorker -ErrorAction SilentlyContinue) -or (Get-Service EcrWorker).Status -ne 'Running') {
            if (-not $WithoutWorker) { throw 'REFUSED: QueueMode Database needs the EcrWorker service Running first' }
            W '!!! STARTED WITHOUT A RUNNING EcrWorker: background jobs (recalculation) do not run, they wait in the database'
        }
        $env:ECR_Jobs__Queue__Mode = 'Database'; $env:ECR_Jobs__Recalculation__Executor = 'Worker'; W 'queue mode Database (executor Worker)'
    } else { $env:ECR_Jobs__Queue__Mode = 'Quartz'; W 'queue mode in-process Quartz (copy: no EcrWorker service)' }   # fx-recalc-queue-mode-fail-closed: no silent default since appsettings.json has none
    if ($Copy) { $env:ECR_Jobs__NightlyRecalculation__Enabled = 'false' }   # the only deliberate difference from live: no uncontrolled nightly recalculation on the copy
    if ($ApiLogDir) { $env:ECR_Logging__File__Directory = $ApiLogDir }
    if ($KeyDir) { $env:ECR_DataProtection__KeyDirectory = $KeyDir }
    if ($LiveEnvFile -and (Test-Path $LiveEnvFile)) {
        $liveEnv = Get-Content $LiveEnvFile -Raw | ConvertFrom-Json
        foreach ($pr in $liveEnv.PSObject.Properties) {
            if ($pr.Name -notin @('ECR_Auth__Negotiate__AllowNtlm', 'ECR_Database__CommandTimeoutSeconds')) { throw "REFUSED: $LiveEnvFile non-whitelisted key $($pr.Name)" }
            if ($pr.Name -eq 'ECR_Database__CommandTimeoutSeconds') { if (-not ([string]$pr.Value -match '^\d{2,4}$' -and [int]$pr.Value -ge 30 -and [int]$pr.Value -le 1800)) { throw 'REFUSED: CommandTimeout 30..1800' } }
            elseif ([string]$pr.Value -notin @('true', 'false')) { throw "REFUSED: $($pr.Name) must be true/false" }
            [Environment]::SetEnvironmentVariable($pr.Name, [string]$pr.Value)
        }
    }
    if ($DryRun) { W "WOULD START: $dn $AppDir\api\Ecr.Api.dll on :$ApiPort$(if ($WebPort -gt 0) { "; node $ServeWeb $AppDir\web $WebPort" }); env: $((Get-ChildItem Env: | Where-Object { $_.Name -like 'ECR_*' -and $_.Name -notmatch 'Password' } | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ' ; ')"; W 'DRY RUN OK - nothing started'; exit 0 }
    $app = Split-Path $AppDir -Leaf; $stamp = Get-Date -Format 'HHmmss'
    $run = @{ FilePath = $dn; ArgumentList = "`"$AppDir\api\Ecr.Api.dll`"" }
    # A self-contained publish (the CI package) cannot be run through dotnet; same folder, environment, port and logs.
    $rc = "$AppDir\api\Ecr.Api.runtimeconfig.json"
    if ((Test-Path $rc) -and (Get-Content $rc -Raw) -match '"includedFrameworks"') { $run = @{ FilePath = "$AppDir\api\Ecr.Api.exe" } }
    $api = Start-Process @run -PassThru -WindowStyle Hidden -WorkingDirectory "$AppDir\api" -RedirectStandardOutput "$LogDir\api-$app-$stamp.log" -RedirectStandardError "$LogDir\api-$app-$stamp.err.log"
    $t = Get-Date; $ok = $false
    foreach ($i in 1..1200) { Start-Sleep -Milliseconds 500; if ($api.HasExited) { break }; try { if ((Invoke-WebRequest "http://localhost:$ApiPort/health/live" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200) { $ok = $true; break } } catch {} }
    if (-not $ok) { throw "API did not come up in 10 min or exited (exited=$($api.HasExited)); see $LogDir\api-$app-$stamp.err.log" }
    W "API live after $([int]((Get-Date) - $t).TotalSeconds)s PID $($api.Id)"
    $webId = 0
    if ($WebPort -gt 0) {
        $web = Start-Process -PassThru -WindowStyle Hidden -FilePath $node -ArgumentList "`"$ServeWeb`" `"$AppDir\web`" $WebPort http://localhost:$ApiPort" -WorkingDirectory (Split-Path $ServeWeb) -RedirectStandardOutput "$LogDir\web-$app.log" -RedirectStandardError "$LogDir\web-$app.err.log"
        Start-Sleep 3; $webId = $web.Id
    }
    @{ app = $AppDir; started = (Get-Date).ToString('o'); api = $api.Id; web = $webId } | ConvertTo-Json | Set-Content $PidsFile
    $flags = [ordered]@{ target = $(if ($Label) { $Label } else { $ExpectHash }); queueMode = $QueueMode; sha = $ExpectHash; started = (Get-Date).ToString('o'); routingOn = $true; purgeEnabled = $true; deleteEnabled = $true; rebuildAfter = $false; fromMonthEnabled = $true; hse400CompositionFromDocument = $false; authNegotiateAllowNtlm = ($env:ECR_Auth__Negotiate__AllowNtlm -eq 'true'); apiPid = $api.Id; webPid = $webId }
    $flags | ConvertTo-Json | Set-Content "$LogDir\launch-flags.json" -Encoding ASCII
    $rw = if ($WebPort -gt 0) { try { (Invoke-WebRequest "http://localhost:$WebPort/" -UseBasicParsing -TimeoutSec 10).StatusCode } catch { $_.Exception.Message } } else { 'n/a' }
    $rr = try { (Invoke-WebRequest "http://localhost:$ApiPort/health/ready" -UseBasicParsing -TimeoutSec 60).StatusCode } catch { $_.Exception.Message }
    W "OK api=$($api.Id) web=$webId web $rw health/ready $rr"
    'OK' | Set-Content $ExitFile
} catch {
    W "FAIL $($_.Exception.Message)"
    if (-not $DryRun) { 'FAIL' | Set-Content $ExitFile }
    exit 1
}
