<#
.SYNOPSIS
    integ-flert-methodologies: parity of the FLERT Script methodologies with the legacy system for any months.

.DESCRIPTION
    0. The catalog folder (-Catalog, outside git) holds the legacy formulas, flert-subjects.json and the scripts generated
       by gen_flert_methodologies.py --dir <catalog>; parity runs those scripts.
    1. extract_parity_fixture.py reads (READ-ONLY, SELECT only) the subject queries and the legacy CalcResult_* from the
       legacy database, the legacy HSE400 month and the ECR composition registries, into flert-parity-<month>.json.gz.
    2. dotnet test runs FlertParityTests on those extracts (ECR_FLERT_PARITY_DIR): the production path of a calc subject run
       (RowsOf -> CalcSubjectEvaluator -> ScriptCalculationModule), one line per type and month in the log:
       rows, legacy results, ECR results, max relative difference, differing rows.

.EXAMPLE
    powershell -File tools\flert\Compare-FlertParity.ps1 -Months 2024-06,2025-03,2026-03
#>
param(
    [Parameter(Mandatory = $true)][string[]]$Months,
    [string]$Server = 'localhost',
    [string]$LegacyDb = 'ECR',
    [string]$AppDb = 'EcrLandUi',
    [string]$Out = 'C:\EcrData\flert-parity',   # outside git: real flaring rows never go to the repository
    [string]$Catalog = $(if ($env:ECR_FLERT_LEGACY_DIR) { $env:ECR_FLERT_LEGACY_DIR } else { 'C:\EcrData\flert-legacy' }),   # outside git too
    [string]$Python = "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe"
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
New-Item -ItemType Directory -Force -Path $Out | Out-Null

& $Python -X utf8 (Join-Path $root 'tools\flert\extract_parity_fixture.py') `
    --months ($Months -join ',') --out $Out --catalog $Catalog --server $Server --legacy-db $LegacyDb --app-db $AppDb
if ($LASTEXITCODE -ne 0) { throw "extract_parity_fixture.py failed ($LASTEXITCODE)" }

$env:ECR_FLERT_PARITY_DIR = $Out
$env:ECR_FLERT_LEGACY_DIR = $Catalog
try {
    & dotnet test (Join-Path $root 'tests\Ecr.Calculations.Tests\Ecr.Calculations.Tests.csproj') `
        --filter 'FullyQualifiedName~FlertParityTests' --logger 'console;verbosity=detailed'
    if ($LASTEXITCODE -ne 0) { throw "FLERT parity is red ($LASTEXITCODE): see the per-type lines above" }
}
finally {
    Remove-Item Env:\ECR_FLERT_PARITY_DIR -ErrorAction SilentlyContinue
    Remove-Item Env:\ECR_FLERT_LEGACY_DIR -ErrorAction SilentlyContinue
}
