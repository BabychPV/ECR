# tools/MigrationBack.Lib.ps1
# The way back of a package (operations-runbook.md 9.1): migration-back.sql takes a database from the last migration of this tree
# back to the last migration of the previous release. That migration is named in ONE place, tools/previous-release-migration.txt:
# change it when a release has been handed out, to the last migration of that release. A forgotten change stops the package: the migrations
# after that one must all be named in the newest docs/release-notes/batch-<n>.md. After the hand-over nothing goes red by itself, the notes and
# the migrations are still those of the release; the first new migration, or the note of the next batch, does.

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

function Get-MigrationsToRemove([Parameter(Mandatory)] [string] $MigrationsDir) {
    $to = Get-PreviousReleaseMigration $MigrationsDir
    return @(Get-MigrationIds $MigrationsDir | Where-Object { [string]::CompareOrdinal($_, $to) -gt 0 })
}

function Assert-PreviousReleaseIsCurrent([Parameter(Mandatory)] [string] $MigrationsDir) {
    $notes = Join-Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'docs') 'release-notes'
    $note = Get-ChildItem -LiteralPath $notes -Filter 'batch-*.md' -File | Where-Object { $_.Name -match '^batch-\d+\.md$' } |
        Sort-Object { [int]($_.BaseName -replace '\D', '') } | Select-Object -Last 1
    if (-not $note) { throw "$notes has no batch-<n>.md." }
    $text = [System.IO.File]::ReadAllText($note.FullName)
    $unnamed = @(Get-MigrationsToRemove $MigrationsDir | Where-Object { $text -notmatch "\b$($_.Substring(15))\b" })
    if ($unnamed.Count) {
        throw ("previous-release-migration.txt names $(Get-PreviousReleaseMigration $MigrationsDir), and $($note.Name) does not name these later migrations: " +
            "$($unnamed -join ', '). A new release: start its batch-<n>.md and put the last migration of the release handed out into the file. " +
            "The same release: name them in $($note.Name).")
    }
}

# The first lines of the script. sqlcmd -b stops at the error; NOEXEC keeps every other tool from running the rest.
function Get-MigrationBackStart([Parameter(Mandatory)] [string] $MigrationsDir) {
    $from = (Get-MigrationIds $MigrationsDir)[-1]
    $to = Get-PreviousReleaseMigration $MigrationsDir
    return (@"
-- ECR way back: from $from to $to
SET NOEXEC OFF;
GO
DECLARE @last nvarchar(150) = (SELECT MAX([MigrationId]) FROM [dbo].[__EFMigrationsHistory]);
IF @last = N'$to'
BEGIN
    PRINT N'The last migration of this database is $to already: nothing to take back, nothing is changed.';
    SET NOEXEC ON;
END;
ELSE IF @last IS NULL OR @last <> N'$from'
BEGIN
    SET @last = ISNULL(@last, N'none');
    RAISERROR(N'This script starts from $from, and the last migration of this database is %s. Nothing is changed.', 16, 1, @last);
    SET NOEXEC ON;
END;
GO
"@ -replace "`r", '') + "`n"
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
    $sql = (Get-MigrationBackStart $MigrationsDir) + [System.IO.File]::ReadAllText($Output).TrimStart([char]0xFEFF) + "`nSET NOEXEC OFF;`nGO`n"
    [System.IO.File]::WriteAllText($Output, $sql, (New-Object System.Text.UTF8Encoding($true)))
    Assert-MigrationBackSql -Path $Output -MigrationsDir $MigrationsDir
}

# The script checks the state of the database first and removes exactly the migrations newer than the previous release.
function Assert-MigrationBackSql([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [string] $MigrationsDir) {
    $to = Get-PreviousReleaseMigration $MigrationsDir
    Assert-PreviousReleaseIsCurrent $MigrationsDir
    $want = @(Get-MigrationsToRemove $MigrationsDir)
    $text = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $Path).Path)
    if (-not $text.Replace("`r", '').StartsWith((Get-MigrationBackStart $MigrationsDir), [System.StringComparison]::Ordinal)) {
        throw 'migration-back.sql does not start with its header and the check of the state of the database (Get-MigrationBackStart).'
    }
    $found = @([regex]::Matches($text, "DELETE FROM (?:\[\w+\]\.)?\[__EFMigrationsHistory\]\s+WHERE \[MigrationId\] = N'([^']+)'") |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    if (($want -join ', ') -ne ($found -join ', ')) {
        throw "migration-back.sql removes [$($found -join ', ')], and the migrations after $to are [$($want -join ', ')]."
    }
}
