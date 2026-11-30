<#
.SYNOPSIS
  Owner access mode (P-1130-ACCESS-ON) through the product API only: users, roles, template limits, document owners,
  assignments, project mode, access matrix. Idempotent: a second run reports "already".
.DESCRIPTION
  Default is PREVIEW (GET only). Changes need -Apply and -ConfirmProject equal to -ProjectCode.
  Passwords are random, written only to -OutFile (outside git), never printed; the product asks to change them at first sign-in.
  Phases: Prepare and Mode and Verify - administrator; Handoffs - signed in as the OWNER of the documents (in owner mode only the
  owner issues assignments), so it is run once per owner; documents of other owners are reported as skipped.
.EXAMPLE
  .\Enable-OwnerAccess.ps1 -BaseUrl http://localhost:5180 -Credential (Get-Credential) -InputDir C:\in -ProjectCode LANDUI2026 -Phase Prepare
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaseUrl,
    [Parameter(Mandatory)][System.Management.Automation.PSCredential]$Credential,
    [Parameter(Mandatory)][string]$InputDir,
    [Parameter(Mandatory)][string]$ProjectCode,
    [Parameter(Mandatory)][ValidateSet('Prepare', 'Mode', 'Handoffs', 'Verify')][string]$Phase,
    [ValidateSet('OwnerScoped', 'Legacy')][string]$Mode = 'OwnerScoped',
    [string]$OutFile,
    [string]$ConfirmProject,
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'AccessOwner.Lib.ps1')
. (Join-Path $PSScriptRoot '..\land\EcrApi.ps1')

if ($Apply -and $Phase -ne 'Verify' -and $ConfirmProject -cne $ProjectCode) { throw "-Apply needs -ConfirmProject '$ProjectCode'." }
$plan = Read-AccessInput -InputDir $InputDir
if ($Apply -and $Phase -eq 'Prepare' -and @($plan.Users).Count -gt 0) { Assert-OutFile $OutFile }

Connect-Ecr -BaseUrl $BaseUrl -User $Credential.UserName -Password $Credential.Password
if ($Apply) { Set-EcrStandConfirmation -Stand $ProjectCode -Url $BaseUrl }
$api = {
    param($Method, $Path, $Body)
    if ($null -eq $Body) { return Invoke-Ecr -Method $Method -Path $Path }
    return Invoke-Ecr -Method $Method -Path $Path -Body $Body
}

$steps = @(switch ($Phase) {
    'Prepare' { Invoke-AccessPrepare -Api $api -Plan $plan -Apply ([bool]$Apply) -OutFile $OutFile }
    'Mode' { Invoke-AccessMode -Api $api -ProjectCode $ProjectCode -Apply ([bool]$Apply) -Mode $Mode }
    'Handoffs' { Invoke-AccessHandoffs -Api $api -Plan $plan -Apply ([bool]$Apply) }
    'Verify' { Get-AccessMatrix -Api $api -Plan $plan -ProjectCode $ProjectCode }
})

if ($Phase -ne 'Verify' -and -not $Apply) { Write-Output 'PREVIEW: nothing changed. Run again with -Apply.' }
$steps | Format-Table -AutoSize | Out-String -Width 200 | Write-Output
if (@($steps | Where-Object { $_.PSObject.Properties['Kind'] -and $_.Kind -eq 'blocked' }).Count -gt 0) { exit 2 }
if ($Phase -eq 'Verify' -and @($steps | Where-Object { -not $_.Ok }).Count -gt 0) { exit 3 }
exit 0
