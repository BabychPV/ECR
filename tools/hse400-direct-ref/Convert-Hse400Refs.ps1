<#
.SYNOPSIS
    hse400-direct-ref P3 (AC-2): converts REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', ...), 'VALUE') to DOCVALUE('HSE400', table, row)
    in the Land template (clone -> publish -> migrate) and in the methodology scripts in force (new versions). Product API only.
.DESCRIPTION
    Preview (default)  GET only: before/after of every formula and script, refusals, gaps, dead formula rows, older versions (AC-11).
    Apply              the same checks; any refusal stops before the first write. A second Apply writes nothing.
    RollbackPreview / Rollback  from apply-state.json of the Apply run (-StateFile).
    Files go to -OutDir. Exit code: 0 ok, 1 error, 2 refusals.
.PARAMETER Credential / PublisherCredential
    API accounts of the caller (PSCredential). The publisher of a methodology version is not its author (four eyes). Without them:
    ECR_USER / ECR_PASSWORD and ECR_PUBLISHER_USER / ECR_PUBLISHER_PASSWORD. Nothing is written to files or logs.
.PARAMETER ConfirmStand  '<host:port>/<database>' of the stand, needed for Apply / Rollback (tools/land/EcrApi.ps1 rule).
.EXAMPLE
    .\Convert-Hse400Refs.ps1 -BaseUrl http://localhost:5195 -Credential $author -OutDir C:\ecr-wt\dref-run -ExpectFromVersion 1.0.21.0
    .\Convert-Hse400Refs.ps1 -Mode Apply -BaseUrl http://localhost:5195 -Database EcrLandB22Reh -ConfirmStand localhost:5195/EcrLandB22Reh -Credential $author -PublisherCredential $reviewer -OutDir C:\ecr-wt\dref-run -ExpectFromVersion 1.0.21.0 -NewVersion 1.0.22.0
#>
[CmdletBinding()]
param(
    [ValidateSet('Preview', 'Apply', 'RollbackPreview', 'Rollback')][string]$Mode = 'Preview',
    [Parameter(Mandatory)][string]$BaseUrl,
    [Parameter(Mandatory)][string]$OutDir,
    [string]$Database, [string]$ConfirmStand, [switch]$AllowLive,
    [pscredential]$Credential, [pscredential]$PublisherCredential,
    [string]$TemplateCode = 'LAND_UI', [string]$SourceTemplate = 'HSE400',
    [string]$ExpectFromVersion, [string]$NewVersion, [int]$ExpectFormulas = 492, [int]$ExpectMethodologies = 5,
    [string]$StateFile, [switch]$SkipOldVersions
)
$ErrorActionPreference = 'Stop'
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
. (Join-Path $here '../land/EcrApi.ps1')
. (Join-Path $here '../land/LandTemplateDraft.Lib.ps1')
. (Join-Path $here 'Hse400DirectRef.Lib.ps1')
Set-StrictMode -Off

$writes = $Mode -in 'Apply', 'Rollback'
Assert-LocalBaseUrl $BaseUrl
if ($writes) {
    Assert-DirectRefDatabase $Database -AllowLive:$AllowLive
    Assert-DirectRefStandPort $BaseUrl $Database -AllowLive:$AllowLive
    Set-EcrStandConfirmation -Stand $ConfirmStand -Url $BaseUrl -Database $Database
}
$standStamp = ''
if (-not [string]::IsNullOrWhiteSpace($Database)) { $standStamp = (([uri]$BaseUrl).Authority + '/' + $Database).ToLowerInvariant() }
if ($Mode -in 'Preview', 'Apply' -and [string]::IsNullOrWhiteSpace($ExpectFromVersion)) { throw '-ExpectFromVersion is needed: the published Land version the conversion starts from (v24 = 1.0.21.0).' }
if ($Mode -like 'Rollback*' -and -not (Test-Path -LiteralPath $StateFile -PathType Leaf)) { throw '-StateFile (apply-state.json of the Apply run) is needed.' }
if ($Mode -like 'Rollback*') {
    if ([string]::IsNullOrWhiteSpace($Database)) { throw '-Database is needed: the state file carries the stamp server/database and is checked against it.' }
    Assert-DirectRefDatabase $Database -AllowLive:$AllowLive
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$utf8 = New-Object Text.UTF8Encoding($false)
function Save-Json([string]$Name, $Value) { [IO.File]::WriteAllText((Join-Path $OutDir $Name), (ConvertTo-Json -InputObject $Value -Depth 8), $utf8) }
function Save-Csv([string]$Name, $Rows) { if (@($Rows).Count -gt 0) { $Rows | Export-Csv -LiteralPath (Join-Path $OutDir $Name) -NoTypeInformation -Encoding UTF8 } }

function Connect-Author { if ($Credential) { Connect-Ecr -BaseUrl $BaseUrl -User $Credential.UserName -Password $Credential.Password } else { Connect-Ecr -BaseUrl $BaseUrl } }
function Connect-Publisher {
    if ($PublisherCredential) { Connect-Ecr -BaseUrl $BaseUrl -User $PublisherCredential.UserName -Password $PublisherCredential.Password; return }
    if ([string]::IsNullOrEmpty($env:ECR_PUBLISHER_USER) -or [string]::IsNullOrEmpty($env:ECR_PUBLISHER_PASSWORD)) { throw 'No publisher account: -PublisherCredential or ECR_PUBLISHER_USER / ECR_PUBLISHER_PASSWORD.' }
    $secure = New-Object Security.SecureString; foreach ($ch in $env:ECR_PUBLISHER_PASSWORD.ToCharArray()) { $secure.AppendChar($ch) }
    Connect-Ecr -BaseUrl $BaseUrl -User $env:ECR_PUBLISHER_USER -Password $secure
}
if ($writes) { Connect-Publisher }   # a missing or wrong publisher account must stop before the first write
Connect-Author

if ($Mode -like 'Rollback*') {
    $state = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $StateFile).Path) | ConvertFrom-Json
    $null = Invoke-DirectRefRollback -State $state -Stand $standStamp -PreviewOnly:($Mode -eq 'RollbackPreview') -AsPublisher { Connect-Publisher } -AsAuthor { Connect-Author }
    Write-Host "$Mode done."
    exit 0
}

$plan = New-DirectRefPlan -TemplateCode $TemplateCode -SourceTemplate $SourceTemplate -ExpectFromVersion $ExpectFromVersion -ExpectFormulas $ExpectFormulas -ExpectMethodologies $ExpectMethodologies
Save-Csv 'formulas-before-after.csv' $plan.Formulas
foreach ($s in @($plan.Scripts)) {
    [IO.File]::WriteAllText((Join-Path $OutDir "$($s.Code)-$($s.FromVersion)-before.ecrs"), [string]$s.Old, $utf8)
    if ($null -ne $s.New) { [IO.File]::WriteAllText((Join-Path $OutDir "$($s.Code)-$($s.NewVersion)-after.ecrs"), [string]$s.New, $utf8) }
}
Save-Csv 'scripts.csv' @($plan.Scripts | Select-Object Code, FromVersionId, FromVersion, NewVersion, EffectiveFrom, Level, Calls)
Save-Csv 'refusals.csv' $plan.Refusals
Save-Csv 'dead-formula-rows.csv' $plan.DeadFormulas
if (@($plan.Gaps).Count -gt 0) { [IO.File]::WriteAllText((Join-Path $OutDir 'gaps.txt'), (@($plan.Gaps) -join "`r`n"), $utf8) }
if (-not $SkipOldVersions -and $Mode -eq 'Preview') { Save-Csv 'old-versions.csv' @(Get-DirectRefOldVersions -TemplateCode $TemplateCode -CurrentVersionId ([int]$plan.Current.id) -SourceTemplate $SourceTemplate) }
Write-Host ("{0} {1} (id {2}): formulas {3} ({4} calls), scripts {5} ({6} calls), documents behind {7}, refusals {8}, gaps {9}, dead formula rows {10}" -f $TemplateCode, $plan.Current.version, $plan.Current.id,
    @($plan.Formulas).Count, (@($plan.Formulas | ForEach-Object { $_.Calls }) | Measure-Object -Sum).Sum, @($plan.Scripts).Count, (@($plan.Scripts | ForEach-Object { $_.Calls }) | Measure-Object -Sum).Sum,
    @($plan.Behind).Count, @($plan.Refusals).Count, @($plan.Gaps).Count, @($plan.DeadFormulas).Count)
foreach ($r in @($plan.Refusals)) { Write-Host "  STOP [$($r.Code)] $($r.Where): $($r.Detail)" }
if (@($plan.Refusals).Count -gt 0) { exit 2 }
if ($Mode -eq 'Preview') { Write-Host "Preview: nothing is written. Files: $OutDir"; exit 0 }

if (-not $NewVersion) { $NewVersion = Get-LandNextVersionNumber -FromVersion ([string]$plan.Current.version) -Taken @($plan.Versions | ForEach-Object { [string]$_.version }) }
$isWork = @($plan.Formulas).Count + @($plan.Scripts).Count + @($plan.Behind).Count -gt 0
$stateFile = Join-Path $OutDir 'apply-state.json'
$prior = if (Test-Path -LiteralPath $stateFile -PathType Leaf) { [IO.File]::ReadAllText($stateFile) | ConvertFrom-Json } else { $null }
$state = Invoke-DirectRefApply -Plan $plan -NewVersion $NewVersion -Stand $standStamp -AsPublisher { Connect-Publisher } -AsAuthor { Connect-Author } -PriorState $prior -OnState { param($s) Save-Json 'apply-state.json' $s }
if ($isWork) { Save-Json 'apply-state.json' $state }   # an empty second Apply must not overwrite the way back
if ($isWork) { Write-Host "Apply done. State for the rollback: $stateFile" } else { Write-Host 'Apply done: nothing was written; the state of the earlier Apply stays the way back.' }
exit 0
