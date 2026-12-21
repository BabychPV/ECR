<#
.SYNOPSIS
    CI job `msi-service-start (windows)`: install the built MSI, start EcrApi and
    EcrWorker under the Service Control Manager and wait for /health/live.
.DESCRIPTION
    The other MSI jobs (`msi (windows)`, `msi-install (windows)`) build, install and
    register the services but never start them. This script closes that gap on an
    ephemeral windows-latest runner:
      1. Database: LocalDB (as `worker (windows)`), schema and seed through
         tools/setup-dev-db.ps1 (the same path smoke.yml and e2e-stand.yml use).
      2. msiexec /i with WORKER_ENABLED=1 and no SERVICE_ACCOUNT: both services run
         as LocalSystem, which can read the throwaway Data Protection certificate.
      3. Service environment written with the functions of tools/deploy-ecr.ps1
         (Set-ServiceEnvironmentVariable, Resolve-JobExecutionConfig): connection
         string for both services, Jobs:Queue:Mode = Database and
         Jobs:Recalculation:Executor = Worker for EcrApi, HTTP transport
         (deploy-ecr.ps1 -AllowHttp) and the Data Protection thumbprint.
      4. Start-Service EcrWorker and EcrApi; wait for Running and for
         GET /health/live = 200 (timeout -HealthTimeoutSec); EcrWorker has no HTTP
         endpoint, so it must stay Running for -WorkerStableSec with the same child
         processes (a child that exits, e.g. on a schema mismatch, is restarted
         with a new pid).
    -BreakConnectionString points both services at a database that does not exist;
    the job must then go red (negative proof).
.NOTES
    Installs services. Runs only on an ephemeral CI runner (GITHUB_ACTIONS=true).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $MsiDir,
    [Parameter(Mandatory)] [string] $LogDir,
    [string] $Database = 'EcrCiSvc',
    [int] $AppPort = 5000,
    [int] $HealthTimeoutSec = 120,
    [int] $WorkerStableSec = 30,
    [switch] $BreakConnectionString
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($env:GITHUB_ACTIONS -ne 'true') {
    throw 'ci-msi-service-start.ps1 installs and starts services: ephemeral CI runner only (GITHUB_ACTIONS=true).'
}

$root = Split-Path $PSScriptRoot -Parent
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$LogDir = (Resolve-Path $LogDir).Path

function Invoke-Native([string] $what, [scriptblock] $body) {
    & $body
    if ($LASTEXITCODE) { throw "$what -> exit code $LASTEXITCODE" }
}

$msi = Get-ChildItem $MsiDir -Filter '*.msi' -Recurse | Select-Object -First 1
if (-not $msi) { throw "No MSI in $MsiDir" }
Write-Host "MSI: $($msi.FullName)"

# -- 1. Database --------------------------------------------------------------
Write-Host '== 1. Database (LocalDB, tools/setup-dev-db.ps1)'
Invoke-Native 'setup-dev-db.ps1' {
    & pwsh -NoProfile -File (Join-Path $root 'tools\setup-dev-db.ps1') -Server '(localdb)\MSSQLLocalDB' `
        -Database $Database -Documents 0 -SmallFiles -RequireFreeGb 0 -StartupTimeoutSec 180
}

# LocalDB stops itself after a few idle minutes and its pipe name changes on every
# start, so start it again and read the pipe just before the services need it.
# The services run as LocalSystem and cannot resolve the runner user's
# (localdb)\MSSQLLocalDB, so they connect through the instance pipe (as D6 in
# ci-msi-install.ps1; Encrypt=false because LocalDB does not encrypt over the pipe).
Invoke-Native 'sqllocaldb start' { sqllocaldb start MSSQLLocalDB | Out-Null }
$info = (& sqllocaldb info MSSQLLocalDB) -join "`n"
$pipe = [regex]::Match($info, 'np:\\\\\.\\pipe\\[^\s]+').Value
if (-not $pipe) { throw "No pipe for MSSQLLocalDB: $info" }
Write-Host "LocalDB pipe: $pipe"

# CI shortcut: db_owner for the LocalSystem login instead of the ecr_service role
# (EcrDbRoles is covered by D6 in msi-install). This job proves the start, not the grants.
$grant = "IF SUSER_ID(N'NT AUTHORITY\SYSTEM') IS NULL CREATE LOGIN [NT AUTHORITY\SYSTEM] FROM WINDOWS; " +
    "USE [$Database]; IF USER_ID(N'NT AUTHORITY\SYSTEM') IS NULL CREATE USER [NT AUTHORITY\SYSTEM] FOR LOGIN [NT AUTHORITY\SYSTEM]; " +
    "ALTER ROLE db_owner ADD MEMBER [NT AUTHORITY\SYSTEM];"
Invoke-Native 'sqlcmd grant' { sqlcmd -S '(localdb)\MSSQLLocalDB' -E -C -b -Q $grant }

# -- 2. MSI -----------------------------------------------------------------------
Write-Host '== 2. msiexec /i (WORKER_ENABLED=1, LocalSystem)'
$p = Start-Process msiexec -ArgumentList "/i `"$($msi.FullName)`" /qn /l*v `"$LogDir\install.log`" WORKER_ENABLED=1 APP_PORT=$AppPort" -Wait -PassThru
if ($p.ExitCode -notin 0, 3010) { throw "msiexec /i -> $($p.ExitCode) (see install.log)" }
foreach ($name in 'EcrApi', 'EcrWorker') {
    $svc = Get-Service $name -ErrorAction SilentlyContinue
    if (-not $svc) { throw "Service $name is not registered after msiexec" }
    Write-Host "  $name registered, status $($svc.Status), start type $($svc.StartType)"
}

# -- 3. Service environment (functions of deploy-ecr.ps1) --------------------------
Write-Host '== 3. Service environment (deploy-ecr.ps1 functions)'
$deploy = Join-Path $root 'tools\deploy-ecr.ps1'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($deploy, [ref] $tokens, [ref] $errors)
if ($errors.Count) { throw "deploy-ecr.ps1 does not parse: $($errors[0].Message)" }
foreach ($fnName in 'Merge-ServiceEnvironmentEntry', 'Set-ServiceEnvironmentVariable', 'Resolve-JobExecutionConfig') {
    $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $fnName }, $true)
    if (-not $fn) { throw "deploy-ecr.ps1 has no function $fnName" }
    . ([scriptblock]::Create($fn.Extent.Text))
}

$targetDb = if ($BreakConnectionString) { "$Database-missing" } else { $Database }
if ($BreakConnectionString) { Write-Host "  NEGATIVE PROOF: connection string points at missing database '$targetDb'" -ForegroundColor Yellow }
$connection = "Server=$pipe;Database=$targetDb;Integrated Security=true;Encrypt=false"
Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_ConnectionStrings__Ecr' -Value $connection
Set-ServiceEnvironmentVariable -ServiceName 'EcrWorker' -Name 'ECR_ConnectionStrings__Ecr' -Value $connection

# deploy-ecr.ps1 -AllowHttp (stand transport): all interfaces, cookie not Secure.
Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ASPNETCORE_URLS' -Value "http://+:$AppPort"
Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_Auth__RequireHttps' -Value 'false'

# Data Protection: Production refuses to start without a protecting certificate (S11).
$cert = New-SelfSignedCertificate -Subject 'CN=ecr-ci-dataprotection' -CertStoreLocation 'Cert:\LocalMachine\My' -KeyExportPolicy Exportable
Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_Auth__DataProtection__CertificateThumbprint' -Value $cert.Thumbprint

$jobs = Resolve-JobExecutionConfig -WorkerEnabled ([bool] (Get-Service EcrWorker -ErrorAction SilentlyContinue))
foreach ($name in $jobs.Set.Keys) { Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name $name -Value $jobs.Set[$name] }

foreach ($name in 'EcrApi', 'EcrWorker') {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
    $entries = @((Get-ItemProperty $key -Name Environment).Environment)
    # Known defect of deploy-ecr.ps1 (found by this job, run 50861744069): on a fresh install
    # Set-ServiceEnvironmentVariable gets $existing = $null (an `if` expression unrolls @()), the
    # merge keeps that $null as an empty first entry, and SCM stops reading REG_MULTI_SZ at the first
    # empty string - the service then sees none of the variables. Removed here until deploy-ecr.ps1
    # is fixed; the warning keeps the defect visible on every run.
    if (@($entries | Where-Object { -not $_ }).Count) {
        Write-Host "::warning::$name Environment written by deploy-ecr.ps1 functions has an empty entry (SCM would ignore every variable after it); removed by the CI job - deploy-ecr.ps1 needs the fix."
        $entries = [string[]] @($entries | Where-Object { $_ })
        Set-ItemProperty -Path $key -Name Environment -Value $entries -Type MultiString
    }
    # Names only: the connection string is not printed.
    Write-Host "  $name Environment: $(($entries | ForEach-Object { $_.Split('=')[0] }) -join ', ')"
}
$apiEnv = @((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi' -Name Environment).Environment)
foreach ($must in 'ECR_Jobs__Queue__Mode=Database', 'ECR_Jobs__Recalculation__Executor=Worker') {
    if ($apiEnv -notcontains $must) { throw "EcrApi Environment has no $must" }
    Write-Host "  EcrApi $must"
}

# -- 4. Start under SCM -----------------------------------------------------------
Write-Host '== 4. Start-Service'
function Wait-Running([string] $name, [int] $timeoutSec) {
    $svc = Get-Service $name
    try { $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds($timeoutSec)) }
    catch { throw "$name did not reach Running within $timeoutSec s (status $((Get-Service $name).Status))" }
    Write-Host "  $name status: Running"
}

Start-Service EcrWorker
Wait-Running 'EcrWorker' 60
Start-Service EcrApi
Wait-Running 'EcrApi' 60

$url = "http://localhost:$AppPort/health/live"
$deadline = (Get-Date).AddSeconds($HealthTimeoutSec)
$ok = $false
while (-not $ok -and (Get-Date) -lt $deadline) {
    if ((Get-Service EcrApi).Status -ne 'Running') { throw "EcrApi stopped while waiting for $url (status $((Get-Service EcrApi).Status))" }
    try {
        $resp = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 5
        $ok = $resp.StatusCode -eq 200
    }
    catch { Start-Sleep -Seconds 3 }
}
if (-not $ok) { throw "$url did not answer 200 within $HealthTimeoutSec s" }
Write-Host "  GET $url -> 200"

# Informational: readiness is not part of the verdict (sources, RCSI etc. are other jobs' concern).
try {
    $ready = Invoke-WebRequest -Uri "http://localhost:$AppPort/health/ready" -UseBasicParsing -TimeoutSec 10 -SkipHttpErrorCheck
    Write-Host "  (info) GET /health/ready -> $($ready.StatusCode) $($ready.Content)"
}
catch { Write-Host "  (info) GET /health/ready failed: $_" }

# -- 5. EcrWorker stays up --------------------------------------------------------
Write-Host "== 5. EcrWorker stays Running for $WorkerStableSec s with the same child processes"
function Get-WorkerChildren {
    @(Get-CimInstance Win32_Process -Filter "Name = 'Ecr.Worker.exe'" |
        Where-Object { $_.CommandLine -match '--child' } | ForEach-Object ProcessId | Sort-Object)
}
$before = Get-WorkerChildren
if ($before.Count -eq 0) { throw 'EcrWorker is Running but has no --child processes' }
Write-Host "  children: $($before.Count) (pids $($before -join ', '))"
Start-Sleep -Seconds $WorkerStableSec
if ((Get-Service EcrWorker).Status -ne 'Running') { throw "EcrWorker left Running within $WorkerStableSec s (status $((Get-Service EcrWorker).Status))" }
$after = Get-WorkerChildren
if (Compare-Object $before $after) {
    throw "EcrWorker children changed within $WorkerStableSec s (before $($before -join ', '); after $($after -join ', ')): a child exited and was restarted"
}
Write-Host "  EcrWorker status: Running after $WorkerStableSec s, children unchanged ($($after.Count))"
if ((Get-Service EcrApi).Status -ne 'Running') { throw 'EcrApi left Running' }
Write-Host 'OK: EcrApi and EcrWorker started under SCM; /health/live = 200.' -ForegroundColor Green
