# A/A / A/B parity pass on a scratch API over a COPY database (DESIGN-calc-speedup.md, P0).
# Triggers the standard recalculations (doc 98 HSE400 202601 Full → B80 cascade; doc 96 Land 202611 Full = the year job of the open months; doc 93 HSE401 202601
# Full), waits until the job queue is idle after each, then writes:
#   <Tag>.jobs.txt  — jobs enqueued by the pass (JobId without its GUID, document, state, attempt, error, final message), sorted;
#   <Tag>.aud.txt   — aud.CellChange rows added by the pass;
#   <Tag>.snap.txt  — calc-parity-snapshot.ps1 after the pass;
#   <Tag>.timing.txt — wall time of each trigger until the queue is idle.
# Compare two passes with calc-parity-compare.ps1. ⛔ Copies only; the account password is read from -Secret and never printed.
param(
    [Parameter(Mandatory)][int]$Port,
    [Parameter(Mandatory)][string]$Secret,
    [Parameter(Mandatory)][string]$Out,
    [Parameter(Mandatory)][string]$Tag,
    [string]$UserName = 'test-calcspeed',
    [string]$Database = 'EcrLandB22Reh')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'calc-sql.ps1')
Assert-CopyDatabase $Database
if ($Port -in 5094, 6094) { throw 'refused: live port' }
New-Item -ItemType Directory -Force $Out | Out-Null
$api = "http://localhost:$Port"

function Get-Scalar([string]$q) { (Invoke-CopyQuery -Database $Database -Query $q)[0][0] }
function Wait-Idle {
    Start-Sleep -Seconds 2
    for ($i = 0; $i -lt 1800; $i++) {
        if ([int](Get-Scalar "SELECT COUNT(*) FROM itg.JobProgress WITH (NOLOCK) WHERE State IN ('Queued','Running')") -eq 0) { return }
        Start-Sleep -Milliseconds 500
    }
    throw 'queue did not become idle in 15 min'
}

Wait-Idle
$seq0 = [long](Get-Scalar 'SELECT ISNULL(MAX(EnqueueSeq), 0) FROM itg.JobProgress')
$aud0 = [long](Get-Scalar 'SELECT ISNULL(MAX(Id), 0) FROM aud.CellChange')

$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$password = [IO.File]::ReadAllText($Secret).Trim()
$login = Invoke-WebRequest -Uri "$api/api/v1/login/local" -Method POST -WebSession $session -UseBasicParsing -ContentType 'application/json' `
    -Body (@{ userName = $UserName; password = $password } | ConvertTo-Json -Compress)
$password = $null
if ($login.StatusCode -ne 200) { throw "login $($login.StatusCode)" }

$timing = New-Object System.Collections.Generic.List[string]
foreach ($step in @(@{ Doc = 98; Period = 202601 }, @{ Doc = 96; Period = 202611 }, @{ Doc = 93; Period = 202601 })) {
    $body = @{ full = $true }
    if ($step.Period) { $body.periodKey = $step.Period }
    $t0 = Get-Date
    $r = Invoke-WebRequest -Uri "$api/api/v1/documents/$($step.Doc)/recalculate" -Method POST -WebSession $session -UseBasicParsing `
        -ContentType 'application/json' -Body ($body | ConvertTo-Json -Compress)
    Wait-Idle
    $timing.Add("doc=$($step.Doc) period=$($step.Period) http=$($r.StatusCode) wall_s=$([math]::Round(((Get-Date) - $t0).TotalSeconds, 1))")
}
[IO.File]::WriteAllLines("$Out\$Tag.timing.txt", $timing)

$jobs = Invoke-CopyQuery -Database $Database -Query @"
SELECT LEFT(JobId, LEN(JobId) - CHARINDEX('~', REVERSE(JobId))), DocumentId, State, Attempt, ISNULL(Error, ''), ISNULL(ErrorCode, ''),
       ISNULL(Message, '')
FROM itg.JobProgress WHERE EnqueueSeq > $seq0
"@
$jobLines = [string[]]@($jobs | ForEach-Object { ($_ | ForEach-Object { Format-CopyValue $_ }) -join '|' })
[Array]::Sort($jobLines, [StringComparer]::Ordinal)
[IO.File]::WriteAllLines("$Out\$Tag.jobs.txt", $jobLines)
$aud = Get-Scalar "SELECT COUNT(*) FROM aud.CellChange WHERE Id > $aud0"
[IO.File]::WriteAllLines("$Out\$Tag.aud.txt", [string[]]@("aud.CellChange added=$aud"))

& (Join-Path $PSScriptRoot 'calc-parity-snapshot.ps1') -Out "$Out\$Tag.snap.txt" -Database $Database
$timing
"jobs=$($jobLines.Count) aud_added=$aud"
