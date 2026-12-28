# tools/MigrationBack.Lib.ps1
# The way back of a package (operations-runbook.md 9.1): migration-back.sql takes a database from the last migration of this tree
# back to the last migration of the previous release. That migration is named in ONE place, tools/previous-release-migration.txt:
# change it when a release has been handed out, to the last migration of that release.

function Get-MigrationIds([Parameter(Mandatory)] [string] $MigrationsDir) {
    return @(Get-ChildItem -LiteralPath $MigrationsDir -Filter '*.cs' -File | Where-Object { $_.Name -match '^\d{14}_[^.]+\.cs$' } |
        ForEach-Object { $_.BaseName } | Sort-Object)
}

function Get-PreviousReleaseMigration([Parameter(Mandatory)] [string] $MigrationsDir) {
    $file = Join-Path $PSScriptRoot 'previous-release-migration.txt'
    $id = [System.IO.File]::ReadAllText($file).Trim()
    if ((Get-MigrationIds $MigrationsDir) -notcontains $id) { throw "$file names '$id', and $MigrationsDir has no such migration." }
    return $id
}

# Writes the script; its first line names both ends, and the runbook compares them with the database.
function New-MigrationBackSql {
    param([Parameter(Mandatory)] [string] $InfraProject, [Parameter(Mandatory)] [string] $MigrationsDir, [Parameter(Mandatory)] [string] $Output)
    $from = (Get-MigrationIds $MigrationsDir)[-1]
    $to = Get-PreviousReleaseMigration $MigrationsDir
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & dotnet ef migrations script $from $to --idempotent --project $InfraProject --startup-project $InfraProject --output $Output | Out-Host }
    finally { $ErrorActionPreference = $previous }
    if ($LASTEXITCODE -or -not (Test-Path -LiteralPath $Output)) { throw "dotnet ef migrations script $from $to ended with code $LASTEXITCODE and left no $Output." }
    $sql = "-- ECR way back: from $from to $to`r`n" + [System.IO.File]::ReadAllText($Output)
    [System.IO.File]::WriteAllText($Output, $sql, (New-Object System.Text.UTF8Encoding($true)))
    Assert-MigrationBackSql -Path $Output -MigrationsDir $MigrationsDir
}

# The script removes exactly the migrations newer than the previous release.
function Assert-MigrationBackSql([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [string] $MigrationsDir) {
    $to = Get-PreviousReleaseMigration $MigrationsDir
    $want = @(Get-MigrationIds $MigrationsDir | Where-Object { [string]::CompareOrdinal($_, $to) -gt 0 })
    $text = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $Path).Path)
    $found = @([regex]::Matches($text, "DELETE FROM (?:\[\w+\]\.)?\[__EFMigrationsHistory\]\s+WHERE \[MigrationId\] = N'([^']+)'") |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    if (($want -join ', ') -ne ($found -join ', ')) {
        throw "migration-back.sql removes [$($found -join ', ')], and the migrations after $to are [$($want -join ', ')]."
    }
}
