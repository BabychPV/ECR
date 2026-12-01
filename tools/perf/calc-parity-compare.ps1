# Compares two parity passes (calc-parity-run.ps1): snapshot, jobs and aud delta. Prints the number of differing lines
# per file and the first differences; exit code 1 when anything differs.
param([Parameter(Mandatory)][string]$Dir, [Parameter(Mandatory)][string]$A, [Parameter(Mandatory)][string]$B, [int]$Show = 20)
$total = 0
foreach ($kind in 'snap', 'jobs', 'aud') {
    $left = @(Get-Content -Encoding utf8 "$Dir\$A.$kind.txt")
    $right = @(Get-Content -Encoding utf8 "$Dir\$B.$kind.txt")
    $diff = @(Compare-Object $left $right -CaseSensitive)
    "$kind : $($left.Count) vs $($right.Count) lines, $($diff.Count) differences"
    $diff | Select-Object -First $Show | ForEach-Object { "  $($_.SideIndicator) $($_.InputObject)" }
    $total += $diff.Count
}
"TOTAL differences: $total"
if ($total -gt 0) { exit 1 }
