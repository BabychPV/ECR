<#
.SYNOPSIS
    How long the mass recalculation of a year takes, on invented data: many documents x 12 months, calculated with 1, 4 and 8 documents at a time.

.DESCRIPTION
    Makes a database of its own (EcrTest_Mass_*), fills it (tools/Ecr.DataGen --mass-build), starts this build's application and worker, presses
    "recalculate the project" and prints for each number of documents at a time: wall time, SQL CPU, pages, statements per document-month, the
    dearest statements, waits, memory of the workers and a checksum of the results. The checksums must be equal. The first round is a warm-up.
    Everything it started or made is stopped and removed at the end. Not a test: CI does not run it.

    To measure another build: check that build out in a worktree, copy tools/Ecr.DataGen and this file into it, and run it there.

.EXAMPLE
    pwsh -File tools/perf/mass-year.ps1 -Folder E:\ecr-mass
    pwsh -File tools/perf/mass-year.ps1 -Folder E:\ecr-mass -Documents 5 -LargeTables 6 -Concurrency 1,2
#>
[CmdletBinding()]
param(
    # Data files, published programs and logs. Give a disk with room: about 10 GB for 150 documents.
    [Parameter(Mandatory)][string]$Folder,
    [string]$Server = 'localhost',
    [int]$Port = 5290,
    [int]$Documents = 150,
    [int[]]$Concurrency = @(1, 4, 8),
    [int]$LargeTables = 60,
    [int]$LargeRows = 25,
    [int]$MediumPercent = 30,
    [int]$Templates = 5,
    [int]$WaitMinutes = 120,
    # Settings of the worker for this run, e.g. 'Jobs:Recalculation:StepBudgetMs=0'.
    [string[]]$Setting = @(),
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
$run = '{0:MMddHHmmss}' -f (Get-Date)
$database = "EcrTest_Mass_$run"
$work = Join-Path $Folder "mass-$run"
$url = "http://localhost:$Port"
$connection = "Server=$Server;Database=$database;Trusted_Connection=True;TrustServerCertificate=True"
$own = @()

function Invoke-Program([string]$What, [scriptblock]$Command) {
    & $Command
    if ($LASTEXITCODE) { throw "$What ended with code $LASTEXITCODE" }
}

# Stops only what this script started: the id and the folder it runs from must both fit.
function Stop-Own($Process) {
    if (-not $Process) { return }
    foreach ($p in @(Get-CimInstance Win32_Process -Filter "ProcessId=$($Process.Id) OR ParentProcessId=$($Process.Id)")) {
        if ("$($p.ExecutablePath)".StartsWith($work, [StringComparison]::OrdinalIgnoreCase)) { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
    }
    Start-Sleep 2
}

function Start-Own([string]$Name, [string[]]$Arguments, [hashtable]$Environment) {
    foreach ($k in $Environment.Keys) { [Environment]::SetEnvironmentVariable($k, $Environment[$k]) }
    try {
        $a = @{ FilePath = "$work\$Name\$Name.exe"; WorkingDirectory = "$work\$Name"; PassThru = $true; WindowStyle = 'Hidden'
            RedirectStandardOutput = "$work\$Name-$(Get-Date -f HHmmss).log"; RedirectStandardError = "$work\$Name-$(Get-Date -f HHmmss).err" }
        if ($Arguments) { $a.ArgumentList = $Arguments }
        $p = Start-Process @a
        $null = $p.Handle
        $p
    } finally { foreach ($k in $Environment.Keys) { [Environment]::SetEnvironmentVariable($k, $null) } }
}

$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
try { $listener.Start(); $listener.Stop() } catch { throw "Port $Port is taken: give another -Port." }
New-Item -ItemType Directory -Force $work | Out-Null
$secret = { 'Aa1-' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(12)) }
$first = & $secret
$names = 'ECR_ConnectionStrings__Ecr', 'ECR_Bootstrap__Password', 'ECR_MASS_PASSWORD', 'MSBUILDDISABLENODEREUSE'
$before = @{}; foreach ($n in $names) { $before[$n] = [Environment]::GetEnvironmentVariable($n) }
$made = $false
$api = $null; $worker = $null
try {
    $env:MSBUILDDISABLENODEREUSE = '1'
    foreach ($p in 'src/Ecr.Api', 'src/Ecr.Worker', 'tools/Ecr.DataGen') {
        Invoke-Program "publish $p" { dotnet publish (Join-Path $root $p) -c Release -v q --nologo -o "$work\$(Split-Path $p -Leaf)" | Select-Object -Last 5 | Out-Host }
    }

    $made = $true
    Invoke-Program 'setup-dev-db' { & (Get-Process -Id $PID).Path -NoProfile -File (Join-Path $root 'tools/setup-dev-db.ps1') -Server $Server -Database $database -Documents 0 -SmallFiles -DataPath $work -RequireFreeGb 0 -BootstrapPassword $first | Select-Object -Last 3 | Out-Host }
    $env:ECR_ConnectionStrings__Ecr = $connection
    $env:ECR_Bootstrap__Password = $first
    $env:ECR_MASS_PASSWORD = & $secret

    $api = Start-Own 'Ecr.Api' @() @{
        ASPNETCORE_URLS = $url; ECR_Auth__RequireHttps = 'false'; ECR_Auth__DataProtection__AllowUnprotectedKeys = 'true'
        ECR_Jobs__Queue__Mode = 'Database'; ECR_Jobs__Recalculation__Executor = 'Worker'; ECR_Logging__File__Directory = "$work\log-api" }
    foreach ($i in 1..180) {
        if ($api.HasExited) { throw "The application ended with code $($api.ExitCode): see $work" }
        try { if ((Invoke-WebRequest "$url/health/live" -TimeoutSec 2).StatusCode -eq 200) { break } } catch { }
        if ($i -eq 180) { throw "The application did not start: see $work" }
        Start-Sleep 1
    }

    $gen = "$work\Ecr.DataGen\Ecr.DataGen.exe"
    Invoke-Program 'mass-build' { & $gen --mass-build --url $url --documents $Documents --large-tables $LargeTables --large-rows $LargeRows --medium-percent $MediumPercent --templates $Templates | Out-Host }

    $sums = @()
    foreach ($n in @($Concurrency[-1]) + $Concurrency) {
        $label = if ($sums.Count) { "$n at a time" } else { "warm-up, $n at a time" }
        $environment = @{
            DOTNET_ENVIRONMENT = 'Production'; ECR_Jobs__Workers__Count = "$n"; ECR_Jobs__Workers__JobMemoryLimitMb = "$(2048 * $n)"
            ECR_Jobs__Recalculation__FanOutMaxConcurrency = "$n"; ECR_Jobs__Recalculation__MaxConcurrent = "$n"; ECR_Logging__File__Directory = "$work\log-worker-$n" }
        foreach ($s in $Setting) { $k, $v = $s -split '=', 2; $environment['ECR_' + $k.Replace(':', '__')] = $v }
        $worker = Start-Own 'Ecr.Worker' @('--supervisor') $environment
        Start-Sleep 10
        if ($worker.HasExited) { throw "The worker ended with code $($worker.ExitCode): see $work" }
        $out = @(& $gen --mass-run --url $url --label $label --worker-folder "$work\Ecr.Worker" --wait-minutes $WaitMinutes)
        $code = $LASTEXITCODE
        $out | Out-Host
        if ($code) { throw "$label ended with code $code" }
        $sums += ($out -match '^checksum ')[0]
        Stop-Own $worker; $worker = $null
    }

    if (@($sums | Sort-Object -Unique).Count -ne 1) { throw "The results differ: $($sums -join '; ')" }
    Write-Host 'The results of all rounds are equal.'
}
finally {
    Stop-Own $worker
    Stop-Own $api
    foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, $before[$n]) }
    if ($Keep) { Write-Host "Kept: database $database, folder $work" }
    else {
        # The name is made here from the time of this run, so the database is this run's own.
        if ($made) { & sqlcmd -S $Server -E -C -b -Q "IF DB_ID('$database') IS NOT NULL BEGIN ALTER DATABASE [$database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$database]; END" | Out-Host }
        if (-not (Get-ChildItem $work -Recurse -Filter "$database*" -ErrorAction SilentlyContinue)) { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
    }
}
