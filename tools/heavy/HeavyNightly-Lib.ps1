# tools/heavy/HeavyNightly-Lib.ps1
# Pure helpers of Invoke-HeavyNightly.ps1 (no I/O to databases or the API) - kept apart so Pester can test them.
# PowerShell 5.1 and 7 compatible.

Set-StrictMode -Version 2.0

# Names the nightly may restore and DROP. Anything else (ECR, EcrLandUi, FLERT, EcrLegacyProd, EcrDev, ...) is refused.
function Assert-NightlyDbName {
    param([Parameter(Mandatory)][string]$Name)
    if ($Name -notmatch '^EcrNightly[A-Za-z0-9_]{0,40}$') {
        throw "REFUSED: database name '$Name' is not an EcrNightly* copy; the nightly never restores or drops anything else."
    }
    foreach ($p in 'ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd') {
        if ($Name -ieq $p) { throw "REFUSED: '$Name' is a protected database (read-only for the nightly)." }
    }
}

# Forbidden live windows (local time): 02:00-02:45 and 03:15-04:15. Returns the window text or $null.
function Get-NightlyForbiddenWindow {
    param([Parameter(Mandatory)][datetime]$Now)
    $m = $Now.Hour * 60 + $Now.Minute
    if ($m -ge 120 -and $m -lt 165) { return '02:00-02:45' }
    if ($m -ge 195 -and $m -lt 255) { return '03:15-04:15' }
    return $null
}

# The calc-subject stream the pi_sync metric syncs: chosen from data, never a fixed id.
# Streams: objects with Id, Code, IsActive, DataSourceId, Rows (rows already synced on the copy).
# -Code given: that stream (must be active with a source). Otherwise the active stream with a source and the most rows
# (ties: the lower Id) - the heaviest PI read on the copy. fx-pi-sync-int0503: /sources/<id>/collect on a view-named
# entity measured an AF element that does not exist (0 points, every night).
function Select-NightlyStream {
    param([Parameter(Mandatory)][AllowEmptyCollection()]$Streams, [string]$Code = '')
    $ok = @(@($Streams) | Where-Object { $null -ne $_ -and [int]$_.IsActive -eq 1 -and $null -ne $_.DataSourceId -and "$($_.DataSourceId)" -ne '' })
    if ($Code) { $ok = @($ok | Where-Object { [string]$_.Code -eq $Code }) }
    if ($ok.Count -eq 0) { throw "no active stream with a data source$(if ($Code) { " named '$Code'" }) on the copy" }
    return @($ok | Sort-Object @{ Expression = { [long]$_.Rows }; Descending = $true }, @{ Expression = { [int]$_.Id }; Descending = $false })[0]
}

# Metric -> limit in seconds (initial values; the coordinator tunes them after the first nights).
function Get-NightlyDefaultLimits {
    return [ordered]@{ pi_sync = 900; recalc_93 = 600; recalc_96 = 600; open_doc = 15; open_head = 3; report = 120 }
}

# Rows: objects with Metric, Seconds (double or $null), Status ('OK' or text). Previous: same shape or $null.
# Flag when: status is not OK, or seconds > limit, or seconds is more than $WorsePct % above the previous night
# (and at least $MinDeltaSec s above it: sub-second noise on a 0.4 s metric is not a regression).
# Line format (hourly): "НІЧ: <що> <с> > <межа>".
function Get-NightlyFlags {
    param(
        [Parameter(Mandatory)]$Rows,
        $Previous = $null,
        [Parameter(Mandatory)]$Limits,
        [double]$WorsePct = 30,
        [double]$MinDeltaSec = 1
    )
    $inv = [Globalization.CultureInfo]::InvariantCulture
    $prevMap = @{}
    if ($null -ne $Previous) { foreach ($p in @($Previous)) { if ($null -ne $p.Seconds) { $prevMap[[string]$p.Metric] = [double]$p.Seconds } } }
    $out = @()
    foreach ($r in @($Rows)) {
        $metric = [string]$r.Metric
        $line = $null
        if ([string]$r.Status -ne 'OK') {
            $secTxt = if ($null -ne $r.Seconds) { ([double]$r.Seconds).ToString('0.#', $inv) } else { 'n/a' }
            $line = "НІЧ: $metric $secTxt > межа ($($r.Status))"
        }
        else {
            $sec = [double]$r.Seconds
            $lim = $null
            if ($Limits.Contains($metric)) { $lim = [double]$Limits[$metric] }
            if ($null -ne $lim -and $sec -gt $lim) {
                $line = [string]::Format($inv, 'НІЧ: {0} {1:0.#} > {2:0.#}', $metric, $sec, $lim)
            }
            elseif ($prevMap.ContainsKey($metric)) {
                $prev = $prevMap[$metric]
                if ($prev -gt 0 -and $sec -gt $prev * (1 + $WorsePct / 100) -and ($sec - $prev) -ge $MinDeltaSec) {
                    $line = [string]::Format($inv, 'НІЧ: {0} {1:0.#} > {2:0.#} (+{3:0} % проти попередньої ночі)', $metric, $sec, ($prev * (1 + $WorsePct / 100)), (($sec / $prev - 1) * 100))
                }
            }
        }
        if ($line) { $out += $line }
    }
    return $out
}

function Write-NightlyTsv {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Rows, [Parameter(Mandatory)]$Limits, $Previous = $null)
    $prevMap = @{}
    if ($null -ne $Previous) { foreach ($p in @($Previous)) { if ($null -ne $p.Seconds) { $prevMap[[string]$p.Metric] = [double]$p.Seconds } } }
    $inv = [Globalization.CultureInfo]::InvariantCulture
    $lines = @("metric`tseconds`tstatus`tlimit`tprev`tdelta_pct`tdetail")
    foreach ($r in @($Rows)) {
        $m = [string]$r.Metric
        $sec = if ($null -ne $r.Seconds) { ([double]$r.Seconds).ToString('0.0', $inv) } else { '' }
        $lim = if ($Limits.Contains($m)) { [string]$Limits[$m] } else { '' }
        $prev = ''; $delta = ''
        if ($prevMap.ContainsKey($m)) {
            $prev = $prevMap[$m].ToString('0.0', $inv)
            if ($prevMap[$m] -gt 0 -and $null -ne $r.Seconds) { $delta = ((([double]$r.Seconds / $prevMap[$m]) - 1) * 100).ToString('0', $inv) }
        }
        $detail = ([string]$r.Detail) -replace "[\t\r\n]+", ' '
        $lines += ($m, $sec, [string]$r.Status, $lim, $prev, $delta, $detail) -join "`t"
    }
    [IO.File]::WriteAllText($Path, (($lines -join "`r`n") + "`r`n"), (New-Object Text.UTF8Encoding $false))
}

function Read-NightlyTsv {
    param([Parameter(Mandatory)][string]$Path)
    $inv = [Globalization.CultureInfo]::InvariantCulture
    $rows = @()
    $first = $true
    foreach ($l in [IO.File]::ReadAllLines($Path)) {
        if ($first) { $first = $false; continue }
        if (-not $l.Trim()) { continue }
        $p = $l -split "`t"
        $sec = $null
        if ($p.Count -gt 1 -and $p[1]) { $sec = [double]::Parse($p[1], $inv) }
        $rows += [pscustomobject]@{ Metric = $p[0]; Seconds = $sec; Status = $(if ($p.Count -gt 2) { $p[2] } else { '' }) }
    }
    return , @($rows)
}

# Newest <yyyy-MM-dd>.tsv in $Dir strictly older than $Today (a rerun the same day compares with the previous night, not itself).
function Get-NightlyPreviousFile {
    param([Parameter(Mandatory)][string]$Dir, [Parameter(Mandatory)][string]$Today)
    if (-not (Test-Path -LiteralPath $Dir)) { return $null }
    $f = Get-ChildItem -LiteralPath $Dir -Filter '*.tsv' -File | Where-Object { $_.BaseName -match '^\d{4}-\d{2}-\d{2}$' -and $_.BaseName -lt $Today } | Sort-Object BaseName | Select-Object -Last 1
    if ($f) { return $f.FullName }
    return $null
}
