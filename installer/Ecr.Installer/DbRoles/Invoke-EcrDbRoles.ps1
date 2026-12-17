<#
.SYNOPSIS
    D-602: ensures the ECR database roles (ecr_service, ecr_legacy_reader) and the service account membership.
.DESCRIPTION
    Run by the MSI deferred custom action EcrDbRoles (DbRoles.wxs) on every install, upgrade and repair,
    IMPERSONATED: it connects with Windows authentication as the installing user, never as SYSTEM.
    Executes ecr-db-roles.sql (generated from tests/Ecr.TestKit/ServiceAccountGrants.cs) as one parameterised
    batch: values travel as SQL parameters, never spliced into the T-SQL text. Exit code 0 = roles in place
    (the script prints "changes = N"; a repeated run prints 0); 1 = failure with the reason (missing right,
    missing schema object, no connection). Nothing secret is printed: Windows auth has no password.
    Members (review of #1200): every account our MSI runs services under - SERVICE_ACCOUNT plus the start
    accounts of the installed services EcrApi and EcrWorker as the SCM reports them (read after InstallServices),
    and, for a local SQL Server, the virtual accounts NT SERVICE\EcrApi / NT SERVICE\EcrWorker of the services
    that exist (live 14.12: EcrWorker runs as NT SERVICE\EcrWorker). LocalSystem / NetworkService / NT SERVICE\*
    reach a REMOTE SQL Server as the computer account DOMAIN\HOST$. Security audit 17.12 (C-3): that login would give
    EVERY process on this computer (any other service, a scheduled task) full ECR data access, so it is NOT granted
    by default. Remote SQL Server + a service under such an identity + no other member (SERVICE_ACCOUNT, a gMSA or a
    dedicated domain account) = failure with the reason. With such a member the computer account is skipped with a
    line in the log. Only an explicit DB_ALLOW_HOST_LOGIN=1 grants it, with a WARNING line.
    The script runs once per account (each run idempotent).
    ASCII only: Windows PowerShell 5.1 and the MSI log.
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File Invoke-EcrDbRoles.ps1 "=sql01" "=EcrWeb" "=DOMAIN\ecr-svc$" "=ECR" "=" "="
    Positional (server, database, service account, legacy database, trust, allow computer account): the MSI CustomAction.Target column holds
    at most 255 characters (ICE03), named parameters do not fit.
    Every value carries a leading '=' (stripped here): under -File an empty argument ("" from an empty MSI property)
    is dropped and the next token would be bound instead.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)] [string] $Server,
    [Parameter(Mandatory, Position = 1)] [string] $Database,
    [Parameter(Position = 2)] [string] $ServiceAccount,
    [Parameter(Position = 3)] [string] $LegacyDatabase,
    [Parameter(Position = 4)] [string] $TrustServerCertificate,
    [Parameter(Position = 5)] [string] $AllowComputerAccount
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Say([string] $text) { [Console]::Out.WriteLine($text) }
function Get-Value([string] $raw) { if ($raw.StartsWith('=')) { $raw.Substring(1) } else { $raw } }
$Server = Get-Value $Server; $Database = Get-Value $Database; $ServiceAccount = Get-Value $ServiceAccount
$LegacyDatabase = Get-Value $LegacyDatabase; $TrustServerCertificate = Get-Value $TrustServerCertificate
$AllowComputerAccount = Get-Value $AllowComputerAccount
if (-not $Server -or -not $Database) { Say 'ECR-DB-ROLES: FAILED - DB_SERVER and DB_NAME are required.'; exit 1 }
foreach ($v in @($Server, $Database, $ServiceAccount, $LegacyDatabase)) {
    if ($v -match '["\r\n]') { Say 'ECR-DB-ROLES: FAILED - a double quote or line break in DB_SERVER, DB_NAME, SERVICE_ACCOUNT or LEGACY_DB.'; exit 1 }
}
# Windows PowerShell 5.1: $PSScriptRoot is empty in param() defaults under -File. The script is always the one
# shipped next to this file (no override: the MSI action must run exactly the generated script).
$scriptPath = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'ecr-db-roles.sql'

$me = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$trust = $TrustServerCertificate -in @('1', 'true', 'True', 'yes')
$allowMachine = $AllowComputerAccount -in @('1', 'true', 'True', 'yes')

function Test-LocalServer([string] $server) {
    $h = ($server -replace '^(tcp|np|lpc|admin):', '').Split(',')[0].Trim()
    $h = $(if ($h.StartsWith('\\')) { $h.Substring(2).Split('\')[0] } else { $h.Split('\')[0] })
    if ($h -match '^\(localdb\)$' -or $h -in @('.', '(local)', 'localhost', '127.0.0.1', '::1')) { return $true }
    return ($h -ieq $env:COMPUTERNAME) -or $h.StartsWith($env:COMPUTERNAME + '.', [StringComparison]::OrdinalIgnoreCase)
}
function Get-ComputerAccount {
    try {
        $sid = (New-Object System.Security.Principal.NTAccount("$env:COMPUTERNAME`$")).Translate([System.Security.Principal.SecurityIdentifier])
        $name = $sid.Translate([System.Security.Principal.NTAccount]).Value
        if ($name -match '^([^\\]+)\\' -and $Matches[1] -ine $env:COMPUTERNAME) { return $name }
    } catch { }
    return $null
}
$local = Test-LocalServer $Server
$machine = $null
# C-3: services that would reach the remote SQL Server only as the computer account and were refused for it.
$refused = New-Object System.Collections.Generic.List[string]
function Resolve-Login([string] $account, [string] $source) {
    $a = $account.Trim()
    if (-not $a) { return $null }
    if ($a.StartsWith('.\')) { $a = $env:COMPUTERNAME + $a.Substring(1) }
    $machineIdentity = $null
    switch -Regex ($a) {
        '^(LocalSystem|NT AUTHORITY\\SYSTEM)$' { $machineIdentity = 'NT AUTHORITY\SYSTEM' }
        '^NT AUTHORITY\\(NetworkService|NETWORK SERVICE)$' { $machineIdentity = 'NT AUTHORITY\NETWORK SERVICE' }
        '^NT AUTHORITY\\(LocalService|LOCAL SERVICE)$' {
            if ($local) { return 'NT AUTHORITY\LOCAL SERVICE' }
            Say "ECR-DB-ROLES: $source runs as LocalService, which has no network identity - not added for remote SQL Server."
            return $null
        }
        '^NT SERVICE\\' { $machineIdentity = $a }
    }
    if (-not $machineIdentity) { return $a }
    if ($local) { return $machineIdentity }
    if (-not $allowMachine) {
        Say "ECR-DB-ROLES: $source runs as $a; the computer account (DOMAIN\HOST`$) is NOT granted for a remote SQL Server - every process on this computer would get ECR data access. Run the services as SERVICE_ACCOUNT (gMSA or dedicated domain account) or pass DB_ALLOW_HOST_LOGIN=1."
        $script:refused.Add($source)
        return $null
    }
    if (-not $script:machine) { $script:machine = Get-ComputerAccount }
    if (-not $script:machine) {
        Say "ECR-DB-ROLES: $source runs as $a; this computer is not in a domain, so a remote SQL Server cannot authenticate it - not added."
        return $null
    }
    Say "ECR-DB-ROLES: WARNING: DB_ALLOW_HOST_LOGIN=1 - $source runs as $a, granting the computer account $($script:machine): every process on this computer that reaches the network as the computer account gets ECR data read/write. Prefer a gMSA or a dedicated domain account (SERVICE_ACCOUNT)."
    return $script:machine
}

$accounts = New-Object System.Collections.Generic.List[string]
function Add-Account([string] $login, [string] $source) {
    if (-not $login) { return }
    foreach ($x in $accounts) { if ($x -ieq $login) { return } }
    $accounts.Add($login)
    Say "ECR-DB-ROLES: member $login (from $source)."
}
if ($ServiceAccount) { Add-Account (Resolve-Login $ServiceAccount 'SERVICE_ACCOUNT') 'SERVICE_ACCOUNT' }
foreach ($name in @('EcrApi', 'EcrWorker')) {
    $svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='$name'" -ErrorAction SilentlyContinue
    if (-not $svc) { continue }
    Add-Account (Resolve-Login ([string]$svc.StartName) "service $name") "service $name"
    if ($local) { Add-Account "NT SERVICE\$name" "service $name (virtual account)" }
}
if ($refused.Count -gt 0 -and $accounts.Count -eq 0) {
    Say ('ECR-DB-ROLES: FAILED - SQL Server is remote and ' + ($refused -join ', ') + ' would reach it only as the computer account. ' +
        'Pass SERVICE_ACCOUNT (deploy-ecr.ps1 -ServiceAccount; gMSA recommended) or, consciously, DB_ALLOW_HOST_LOGIN=1.')
    exit 1
}
if ($accounts.Count -eq 0) { $accounts.Add('') }

Say ("ECR-DB-ROLES: server '{0}' ({1}), database '{2}', legacy database '{3}', as '{4}'." -f `
    $Server, $(if ($local) { 'local' } else { 'remote' }), $Database, $(if ($LegacyDatabase) { $LegacyDatabase } else { '(none)' }), $me)

$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$builder['Data Source'] = $Server
$builder['Initial Catalog'] = $Database
$builder['Integrated Security'] = $true
# Always encrypted, except SQL Server Express LocalDB: it does not support encryption at all ("does not support
# encryption" / failed pre-login) and is reachable only from this computer (shared memory / local named pipe).
$builder['Encrypt'] = -not ($Server -match '(?i)^\(localdb\)\\|\\pipe\\LOCALDB#')
$builder['TrustServerCertificate'] = $trust
$builder['Application Name'] = 'ECR MSI db roles'
$builder['Connect Timeout'] = 30

$connection = New-Object System.Data.SqlClient.SqlConnection $builder.ConnectionString
$connection.add_InfoMessage({ param($sender, $e) foreach ($m in $e.Errors) { [Console]::Out.WriteLine($m.Message) } })
try {
    try { $connection.Open() }
    catch {
        Say ("ECR-DB-ROLES: FAILED - cannot open database '{0}' on '{1}' as '{2}': {3}" -f $Database, $Server, $me, $_.Exception.GetBaseException().Message)
        Say ('ECR-DB-ROLES: the installing user needs a SQL Server login with db_owner in the ECR database ' +
            '(and ALTER ANY LOGIN if the service login does not exist yet). For a self-signed SQL certificate pass DB_TRUST_SERVER_CERTIFICATE=1.')
        exit 1
    }
    $sql = [System.IO.File]::ReadAllText($scriptPath, [System.Text.Encoding]::UTF8)
    $total = 0
    foreach ($account in $accounts) {
        $command = $connection.CreateCommand()
        $command.CommandTimeout = 300
        $command.CommandText = $sql
        # 256, not sysname: a longer value must reach the script, which rejects it (THROW 50006) instead of truncating.
        $p = $command.Parameters.Add('@ServiceAccount', [System.Data.SqlDbType]::NVarChar, 256)
        $p.Value = $(if ($account) { $account } else { [DBNull]::Value })
        $p = $command.Parameters.Add('@LegacyDatabase', [System.Data.SqlDbType]::NVarChar, 256)
        $p.Value = $(if ($LegacyDatabase) { $LegacyDatabase } else { [DBNull]::Value })
        try { $total += [int]$command.ExecuteScalar() }
        catch {
            Say ('ECR-DB-ROLES: FAILED - ' + $_.Exception.GetBaseException().Message)
            exit 1
        }
    }
    Say "ECR-DB-ROLES: OK, changes = $total."
    exit 0
}
finally {
    $connection.Dispose()
}
