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
    ASCII only: Windows PowerShell 5.1 and the MSI log.
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File Invoke-EcrDbRoles.ps1 -Server "=sql01" -Database "=EcrWeb" `
        -ServiceAccount "=DOMAIN\ecr-svc$" -LegacyDatabase "=ECR" -TrustServerCertificate "="
    Every value carries a leading '=' (stripped here): under -File an empty argument ("" from an empty MSI property)
    is dropped and the next token would be bound instead.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Server,
    [Parameter(Mandatory)] [string] $Database,
    [string] $ServiceAccount,
    [string] $LegacyDatabase,
    [string] $TrustServerCertificate,
    [string] $ScriptPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Say([string] $text) { [Console]::Out.WriteLine($text) }
function Get-Value([string] $raw) { if ($raw.StartsWith('=')) { $raw.Substring(1) } else { $raw } }
$Server = Get-Value $Server; $Database = Get-Value $Database; $ServiceAccount = Get-Value $ServiceAccount
$LegacyDatabase = Get-Value $LegacyDatabase; $TrustServerCertificate = Get-Value $TrustServerCertificate
if (-not $Server -or -not $Database) { Say 'ECR-DB-ROLES: FAILED - DB_SERVER and DB_NAME are required.'; exit 1 }
# Windows PowerShell 5.1: $PSScriptRoot in a param() default is empty under -File.
if (-not $ScriptPath) { $ScriptPath = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'ecr-db-roles.sql' }

$me = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$trust = $TrustServerCertificate -in @('1', 'true', 'True', 'yes')
Say ("ECR-DB-ROLES: server '{0}', database '{1}', service account '{2}', legacy database '{3}', as '{4}'." -f `
    $Server, $Database, $(if ($ServiceAccount) { $ServiceAccount } else { '(none)' }), $(if ($LegacyDatabase) { $LegacyDatabase } else { '(none)' }), $me)

$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$builder['Data Source'] = $Server
$builder['Initial Catalog'] = $Database
$builder['Integrated Security'] = $true
$builder['Encrypt'] = $true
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
    $command = $connection.CreateCommand()
    $command.CommandTimeout = 300
    $command.CommandText = [System.IO.File]::ReadAllText($ScriptPath, [System.Text.Encoding]::UTF8)
    $p = $command.Parameters.Add('@ServiceAccount', [System.Data.SqlDbType]::NVarChar, 256)
    $p.Value = $(if ($ServiceAccount) { $ServiceAccount } else { [DBNull]::Value })
    $p = $command.Parameters.Add('@LegacyDatabase', [System.Data.SqlDbType]::NVarChar, 128)
    $p.Value = $(if ($LegacyDatabase) { $LegacyDatabase } else { [DBNull]::Value })
    try { $changes = $command.ExecuteScalar() }
    catch {
        Say ('ECR-DB-ROLES: FAILED - ' + $_.Exception.GetBaseException().Message)
        exit 1
    }
    Say "ECR-DB-ROLES: OK, changes = $changes."
    exit 0
}
finally {
    $connection.Dispose()
}
