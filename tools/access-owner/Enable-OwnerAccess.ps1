<#
.SYNOPSIS
  Owner access mode (P-1130-ACCESS-ON) through the product API only: users, roles, template limits, document owners,
  assignments, project mode, access matrix. Idempotent: a second run reports "already".
.DESCRIPTION
  Default is PREVIEW (GET only). Changes need -Apply and -ConfirmProject equal to -ProjectCode.
  Passwords are random, written only to -OutFile (outside git), never printed; the product asks to change them at first sign-in.
  WARNING: -OutFile holds one-time passwords in plain text. The tool limits its access to the current user, Administrators and
  SYSTEM (mode 600 outside Windows) before the first password is written; keep it off shared folders and delete it once the
  owners have set their own passwords.
  All phases run as the administrator (-Credential). Handoffs: the administrator may issue assignments on any document (AC-44);
  a document where the server does not allow it is reported as skipped. Optional: Handoffs with -OutFile (the file of Prepare)
  signs in as each owner of owners.csv instead, changing the one-time password through the product API at the first sign-in.
.EXAMPLE
  .\Enable-OwnerAccess.ps1 -BaseUrl http://localhost:5180 -Credential (Get-Credential) -InputDir C:\in -ProjectCode LANDUI2026 -Phase Prepare
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaseUrl,
    [System.Management.Automation.PSCredential]$Credential,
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

$asOwners = $Phase -eq 'Handoffs' -and -not [string]::IsNullOrWhiteSpace($OutFile)
if ($asOwners) { Assert-OutFile $OutFile }
elseif ($null -eq $Credential) { throw '-Credential is required (only -Phase Handoffs with -OutFile signs in as the owners).' }
else { Connect-Ecr -BaseUrl $BaseUrl -User $Credential.UserName -Password $Credential.Password }
# The person confirms the project (-ConfirmProject above); the shared client asks for the confirmation of the address.
if ($Apply) { Set-EcrStandConfirmation -Stand $BaseUrl -Url $BaseUrl }
$api = {
    param($Method, $Path, $Body)
    if ($null -eq $Body) { return Invoke-Ecr -Method $Method -Path $Path }
    return Invoke-Ecr -Method $Method -Path $Path -Body $Body
}

$signIn = {
    param($UserName, $Secret)
    $secure = New-Object System.Security.SecureString
    foreach ($ch in $Secret.ToCharArray()) { $secure.AppendChar($ch) }
    try { Connect-Ecr -BaseUrl $BaseUrl -User $UserName -Password $secure; return $true } catch { return $false }
}

$steps = @(switch ($Phase) {
    'Prepare' { Invoke-AccessPrepare -Api $api -Plan $plan -Apply ([bool]$Apply) -OutFile $OutFile }
    'Mode' { Invoke-AccessMode -Api $api -ProjectCode $ProjectCode -Apply ([bool]$Apply) -Mode $Mode }
    'Handoffs' {
        if ($asOwners) { Invoke-AccessOwnerHandoffs -Api $api -SignIn $signIn -Plan $plan -Apply ([bool]$Apply) -OutFile $OutFile }
        else { Invoke-AccessHandoffs -Api $api -Plan $plan -Apply ([bool]$Apply) }
    }
    'Verify' { Get-AccessMatrix -Api $api -Plan $plan -ProjectCode $ProjectCode }
})

if ($Phase -ne 'Verify' -and -not $Apply) { Write-Output 'PREVIEW: nothing changed. Run again with -Apply.' }
$steps | Format-Table -AutoSize | Out-String -Width 200 | Write-Output
if (@($steps | Where-Object { $_.PSObject.Properties['Kind'] -and $_.Kind -eq 'blocked' }).Count -gt 0) { exit 2 }
if ($Phase -eq 'Verify' -and @($steps | Where-Object { -not $_.Ok }).Count -gt 0) { exit 3 }
exit 0
