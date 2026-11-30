# tools/hse400-direct-ref/Hse400DirectRef.Lib.ps1
# hse400-direct-ref P3: REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', year, month, table, row), 'VALUE') -> DOCVALUE('HSE400', table, row).
#
#   New-DirectRefCatalog        tables/rows of the source template (expressions/metadata.sources) + every code the formulas can ask for
#   Convert-DirectRefText       one formula or script text; anything but the known shape is a refusal and no text is returned
#   New-DirectRefPlan           reads the stand (GET only) -> full before/after list + refusals
#   Invoke-DirectRefApply       clone + PUT formula + publish + new methodology versions + migrate-version (product API only)
#   Invoke-DirectRefRollback    documents back to the old version, old scripts in force again
#   Get-DirectRefOldVersions    AC-11 list; Compare-DirectRefCapture - AC-12 parity
#
# Needs Invoke-Ecr (tools/land/EcrApi.ps1). ASCII only (Windows PowerShell 5.1 without BOM).

$script:DirectRefRegistry = 'LAND_HSE400_COMPOSITION'
$script:DirectRefBinding = 'HSE400_LAND_COMPOSITION'

function New-DirectRefRefusal {
    param([string]$Code, [string]$Detail, [string]$Where = '')
    return [pscustomobject]@{ Code = $Code; Where = $Where; Detail = $Detail }
}

# ---------------------------------------------------------------- text

function Get-DirectRefTokens {
    # Lexer.cs / ScriptLexer.cs rules that matter here: strings (formula: '' doubles; script: backslash, both quotes), script comments.
    param([string]$Text, [ValidateSet('Formula', 'Script')][string]$Dialect)
    if ($Dialect -eq 'Formula') { $rx = "(?s)(?<skip>\s+)|(?<str>'(?:[^']|'')*')|(?<id>[\p{L}_][\p{L}\p{Nd}_]*)|(?<num>\d+(?:\.\d+)?)|(?<op>.)" }
    else { $rx = '(?s)(?<skip>\s+|//[^\n]*|/\*.*?\*/)|(?<str>"(?:[^"\\\r\n]|\\.)*"|''(?:[^''\\\r\n]|\\.)*'')|(?<id>[\p{L}_][\p{L}\p{Nd}_]*)|(?<num>\d+(?:\.\d+)?)|(?<op>.)' }
    $list = New-Object 'System.Collections.Generic.List[object]'
    foreach ($m in [regex]::Matches($Text, $rx)) {
        if ($m.Groups['skip'].Success) { continue }
        $kind = if ($m.Groups['str'].Success) { 'str' } elseif ($m.Groups['id'].Success) { 'id' } elseif ($m.Groups['num'].Success) { 'num' } else { 'op' }
        $value = $m.Value
        if ($kind -eq 'str') { $value = $value.Substring(1, $value.Length - 2); if ($Dialect -eq 'Formula') { $value = $value.Replace("''", "'") } }
        $list.Add([pscustomobject]@{ K = $kind; V = $value; S = $m.Index; E = $m.Index + $m.Length })
    }
    return , $list.ToArray()
}

function Get-DirectRefCall {
    # Call NAME( ... ) whose name token is at $At -> @{ Close; Args = @(@(first, last) ...) } or $null when it is not a call / not closed.
    param([object[]]$Tokens, [int]$At)
    if ($At + 1 -ge $Tokens.Count -or $Tokens[$At].K -ne 'id' -or $Tokens[$At + 1].V -ne '(' -or $Tokens[$At + 1].K -ne 'op') { return $null }
    $depth = 0; $ranges = New-Object 'System.Collections.Generic.List[object]'; $from = $At + 2
    for ($i = $At + 1; $i -lt $Tokens.Count; $i++) {
        $t = $Tokens[$i]
        if ($t.K -ne 'op') { continue }
        if ('([{'.Contains($t.V)) { $depth++ }
        elseif (')]}'.Contains($t.V)) {
            $depth--
            if ($depth -eq 0) {
                if ($i -gt $from -or $ranges.Count -gt 0) { $ranges.Add(@($from, ($i - 1))) }
                return [pscustomobject]@{ Close = $i; Args = $ranges.ToArray() }
            }
        }
        elseif ($t.V -eq ',' -and $depth -eq 1) { $ranges.Add(@($from, ($i - 1))); $from = $i + 1 }
    }
    return $null
}

function Get-DirectRefNorm {
    param([object[]]$Tokens, [int]$First, [int]$Last)
    if ($Last -lt $First) { return '' }
    return (@($Tokens[$First..$Last] | ForEach-Object { if ($_.K -eq 'str') { '"' + $_.V + '"' } else { $_.V } }) -join ' ')
}

function Test-DirectRefLookup {
    # Argument is exactly REGFIELD(REGFIND('<registry>', X), '<field>') with one key argument.
    param([object[]]$Tokens, [object[]]$Range, [string]$Registry, [string]$Field)
    $outer = if ($Tokens[$Range[0]].V -ieq 'REGFIELD') { Get-DirectRefCall -Tokens $Tokens -At $Range[0] } else { $null }
    if ($null -eq $outer -or $outer.Close -ne $Range[1] -or $outer.Args.Count -ne 2) { return $false }
    $a = $outer.Args[0]; $b = $outer.Args[1]
    if ($b[0] -ne $b[1] -or $Tokens[$b[0]].K -ne 'str' -or $Tokens[$b[0]].V -cne $Field) { return $false }
    $inner = if ($Tokens[$a[0]].V -ieq 'REGFIND') { Get-DirectRefCall -Tokens $Tokens -At $a[0] } else { $null }
    if ($null -eq $inner -or $inner.Close -ne $a[1] -or $inner.Args.Count -ne 2) { return $false }
    $r = $inner.Args[0]
    return ($r[0] -eq $r[1] -and $Tokens[$r[0]].K -eq 'str' -and $Tokens[$r[0]].V -ceq $Registry)
}

function Test-DirectRefFuelGasGuard {
    # ECW_C12_01: the call stands in the TRUE branch of `row.Land_Streams in ("Fuel gas") ? ... : null`, so the pass-through branch
    # (row.Land_Streams, e.g. "1-D1", which is no HSE400 table) is never evaluated.
    param([object[]]$Tokens, [int]$At)
    $want = 'row . Land_Streams in ( "Fuel gas" ) ?'
    $start = $At - 1
    while ($start -ge 0 -and -not ($Tokens[$start].K -eq 'op' -and ';{}'.Contains($Tokens[$start].V))) { $start-- }
    for ($i = $start + 1; $i + 7 -lt $At; $i++) {
        if ($Tokens[$i].V -cne 'row' -or (Get-DirectRefNorm -Tokens $Tokens -First $i -Last ($i + 7)) -cne $want) { continue }
        $depth = 0
        for ($k = $i + 8; $k -lt $At; $k++) {
            if ($Tokens[$k].K -ne 'op') { continue }
            if ('([{'.Contains($Tokens[$k].V)) { $depth++ } elseif (')]}'.Contains($Tokens[$k].V)) { $depth-- }
            elseif ($Tokens[$k].V -eq ':' -and $depth -le 0) { $depth = -1000 }
            if ($depth -lt 0) { break }
        }
        if ($depth -ge 0) { return $true }
    }
    return $false
}

function New-DirectRefCatalog {
    <#
    .SYNOPSIS
        Every code the converted text can ask for maps to exactly one table / row of the source template.
    .DESCRIPTION
        Sources = expressions/metadata.sources (what DOCVALUE really finds). Prefixes = PREFIX of LAND_HSE400_STREAM, Indicators =
        INDICATOR of LAND_HSE400_SUBSTANCE. A table in two spellings, a row twice in a table, a prefix that is no table, an indicator no
        table has -> codeNotUnique. An indicator some tables do not have is a Gap: #N/A there today as well, listed, not a stop.
    #>
    param([object[]]$Sources = @(), [string]$SourceTemplate, [string[]]$Prefixes = @(), [string[]]$Indicators = @())
    $refusals = New-Object 'System.Collections.Generic.List[object]'
    $tables = @{}; $gaps = New-Object 'System.Collections.Generic.List[string]'
    $tpl = @($Sources | Where-Object { $_ -and [string]$_.code -eq $SourceTemplate })
    if ($tpl.Count -ne 1) { $refusals.Add((New-DirectRefRefusal 'wrongStart' "source template $SourceTemplate is listed $($tpl.Count) time(s) in expressions/metadata.sources (one document per project, published version?)")) }
    else {
        foreach ($t in @($tpl[0].tables)) {
            $key = ([string]$t.code).ToUpperInvariant()
            if ($tables.ContainsKey($key)) { $refusals.Add((New-DirectRefRefusal 'codeNotUnique' "table $($t.code) is listed twice")); continue }
            $rows = @{}
            foreach ($r in @($t.rows)) { $rk = ([string]$r).ToUpperInvariant(); $rows[$rk] = 1 + [int]$rows[$rk] }
            foreach ($rk in @($rows.Keys | Where-Object { $rows[$_] -gt 1 })) { $refusals.Add((New-DirectRefRefusal 'codeNotUnique' "row $rk is listed $($rows[$rk]) times in table $($t.code)")) }
            $tables[$key] = $rows
        }
        foreach ($p in @($Prefixes | Sort-Object -Unique)) {
            if (-not $tables.ContainsKey($p.ToUpperInvariant())) { $refusals.Add((New-DirectRefRefusal 'codeNotUnique' "stream prefix $p of LAND_HSE400_STREAM is no table of $SourceTemplate")) }
        }
        foreach ($i in @($Indicators | Sort-Object -Unique)) {
            $missing = @($tables.Keys | Where-Object { -not $tables[$_].ContainsKey($i.ToUpperInvariant()) } | Sort-Object)
            if ($missing.Count -eq $tables.Count) { $refusals.Add((New-DirectRefRefusal 'codeNotUnique' "indicator $i of LAND_HSE400_SUBSTANCE is a row of no table of $SourceTemplate")) }
            else { foreach ($t in $missing) { $gaps.Add("$t.$i") } }
        }
    }
    return [pscustomobject]@{ SourceTemplate = $SourceTemplate; Tables = $tables; Refusals = $refusals.ToArray(); Gaps = $gaps.ToArray() }
}

function Convert-DirectRefText {
    <#
    .SYNOPSIS
        Converts one text. Returns @{ Text ($null when refused); Calls; Refusals }. Table and row arguments are kept as written.
    .PARAMETER ColumnMonth  MonthNumber of the formula's column; $null - not a month column (formula dialect only).
    #>
    param([AllowEmptyString()][string]$Text, [Parameter(Mandatory)][ValidateSet('Formula', 'Script')][string]$Dialect, $ColumnMonth = $null, [Parameter(Mandatory)]$Catalog)
    if ($Text.IndexOf($script:DirectRefRegistry, [StringComparison]::OrdinalIgnoreCase) -lt 0) {
        return [pscustomobject]@{ Text = $Text; Calls = 0; Refusals = @() }
    }
    $bad = New-Object 'System.Collections.Generic.List[object]'
    $tokens = Get-DirectRefTokens -Text $Text -Dialect $Dialect
    $edits = New-Object 'System.Collections.Generic.List[object]'
    $known = @{}   # token index of the registry literal of a call already judged
    $quote = if ($Dialect -eq 'Formula') { "'" } else { '"' }

    for ($i = 0; $i -lt $tokens.Count; $i++) {
        $t = $tokens[$i]
        if ($t.K -eq 'op' -and ($t.V -eq "'" -or $t.V -eq '"')) { $bad.Add((New-DirectRefRefusal 'unknownShape' "unclosed string at $($t.S)")); continue }
        if ($t.K -ne 'id' -or $t.V -ine 'REGFIELD') { continue }
        $outer = Get-DirectRefCall -Tokens $tokens -At $i
        if ($null -eq $outer -or $outer.Args.Count -lt 1) { continue }
        $a = $outer.Args[0]
        $inner = if ($tokens[$a[0]].V -ieq 'REGFIND') { Get-DirectRefCall -Tokens $tokens -At $a[0] } else { $null }
        if ($null -eq $inner -or $inner.Close -ne $a[1] -or $inner.Args.Count -lt 1) { continue }
        $reg = $inner.Args[0]
        if ($reg[0] -ne $reg[1] -or $tokens[$reg[0]].K -ne 'str' -or $tokens[$reg[0]].V -ine $script:DirectRefRegistry) { continue }
        $known[$reg[0]] = $true

        $field = if ($outer.Args.Count -eq 2) { Get-DirectRefNorm -Tokens $tokens -First $outer.Args[1][0] -Last $outer.Args[1][1] } else { '' }
        if ($field -cne '"VALUE"') { $bad.Add((New-DirectRefRefusal 'unknownShape' "field $field instead of 'VALUE'")); continue }
        if ($inner.Args.Count -ne 5) { $bad.Add((New-DirectRefRefusal 'unknownShape' "$($inner.Args.Count - 1) key argument(s) instead of 4")); continue }
        $norm = @($inner.Args | ForEach-Object { Get-DirectRefNorm -Tokens $tokens -First $_[0] -Last $_[1] })
        $wantYear = if ($Dialect -eq 'Formula') { '[ Period ] . Year' } else { 'period . Year' }
        if ($norm[1] -cne $wantYear) { $bad.Add((New-DirectRefRefusal 'yearNotPeriod' "year is '$($norm[1])', not the year of the period")); continue }

        if ($Dialect -eq 'Script') {
            if ($norm[2] -cne 'period . Month') { $bad.Add((New-DirectRefRefusal 'unknownShape' "month is '$($norm[2])', not period.Month")); continue }
        }
        elseif ($norm[2] -notmatch '^(1[0-2]|[1-9])$') { $bad.Add((New-DirectRefRefusal 'unknownShape' "month is '$($norm[2])', not a literal 1..12")); continue }
        elseif ($null -eq $ColumnMonth -or [int]$norm[2] -ne [int]$ColumnMonth) {
            $bad.Add((New-DirectRefRefusal 'monthMismatch' "month literal $($norm[2]), month of the column: $(if ($null -eq $ColumnMonth) { 'not a month column' } else { $ColumnMonth })")); continue
        }

        # table
        $tr = $inner.Args[3]
        if ($tr[0] -eq $tr[1] -and $tokens[$tr[0]].K -eq 'str') {
            if (-not $Catalog.Tables.ContainsKey($tokens[$tr[0]].V.ToUpperInvariant())) { $bad.Add((New-DirectRefRefusal 'codeNotUnique' "table '$($tokens[$tr[0]].V)' is no table of $($Catalog.SourceTemplate)")); continue }
        }
        elseif (Test-DirectRefLookup -Tokens $tokens -Range $tr -Registry 'LAND_HSE400_STREAM' -Field 'PREFIX') { }
        elseif ($Dialect -eq 'Script' -and $norm[3] -cmatch '^row \. Land_Streams = = "Fuel gas" \? "(?<t>[^"]+)" : row \. Land_Streams$') {
            $literal = $Matches['t']
            if (-not $Catalog.Tables.ContainsKey($literal.ToUpperInvariant())) { $bad.Add((New-DirectRefRefusal 'codeNotUnique' "table '$literal' is no table of $($Catalog.SourceTemplate)")); continue }
            if (-not (Test-DirectRefFuelGasGuard -Tokens $tokens -At $i)) { $bad.Add((New-DirectRefRefusal 'unknownShape' 'row.Land_Streams as the table outside the "Fuel gas" branch')); continue }
        }
        else { $bad.Add((New-DirectRefRefusal 'unknownShape' "table argument '$($norm[3])'")); continue }

        # row
        $rr = $inner.Args[4]
        if ($rr[0] -eq $rr[1] -and $tokens[$rr[0]].K -eq 'str') {
            $row = $tokens[$rr[0]].V.ToUpperInvariant()
            $without = @($Catalog.Tables.Keys | Where-Object { -not $Catalog.Tables[$_].ContainsKey($row) -or $Catalog.Tables[$_][$row] -ne 1 } | Sort-Object)
            if ($without.Count -gt 0 -or $Catalog.Tables.Count -eq 0) { $bad.Add((New-DirectRefRefusal 'codeNotUnique' "row '$($tokens[$rr[0]].V)' is not exactly one row in: $($without -join ', ')")); continue }
        }
        elseif ((Test-DirectRefLookup -Tokens $tokens -Range $rr -Registry 'LAND_HSE400_SUBSTANCE' -Field 'INDICATOR') -and $norm[4] -cmatch 'CURRENT_SUBSTANCE \( \)') { }
        else { $bad.Add((New-DirectRefRefusal 'unknownShape' "row argument '$($norm[4])'")); continue }

        $table = $Text.Substring($tokens[$tr[0]].S, $tokens[$tr[1]].E - $tokens[$tr[0]].S)
        $rowText = $Text.Substring($tokens[$rr[0]].S, $tokens[$rr[1]].E - $tokens[$rr[0]].S)
        $edits.Add([pscustomobject]@{ S = $t.S; E = $tokens[$outer.Close].E; New = "DOCVALUE($quote$($Catalog.SourceTemplate)$quote, $table, $rowText)" })
    }
    for ($i = 0; $i -lt $tokens.Count; $i++) {
        if ($tokens[$i].K -eq 'str' -and $tokens[$i].V -ieq $script:DirectRefRegistry -and -not $known.ContainsKey($i)) {
            $bad.Add((New-DirectRefRefusal 'unknownShape' "the registry is used outside REGFIELD(REGFIND(...), 'VALUE') at $($tokens[$i].S)"))
        }
    }
    $sb = New-Object Text.StringBuilder; $pos = 0
    foreach ($e in $edits) { $null = $sb.Append($Text, $pos, $e.S - $pos).Append($e.New); $pos = $e.E }
    $null = $sb.Append($Text, $pos, $Text.Length - $pos)
    $new = $sb.ToString()
    if ($bad.Count -eq 0 -and $new.IndexOf($script:DirectRefRegistry, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $bad.Add((New-DirectRefRefusal 'leftover' "$($script:DirectRefRegistry) is still in the text (comment or part of a string)")) }
    return [pscustomobject]@{ Text = $(if ($bad.Count -gt 0) { $null } else { $new }); Calls = $edits.Count; Refusals = $bad.ToArray() }
}

# ---------------------------------------------------------------- stand (API)

function Invoke-DirectRefApi {
    param([string]$Method, [string]$Path, $Body = $null, [int[]]$Ok = @(200, 201, 204))
    for ($n = 0; $true; $n++) {
        $r = if ($null -eq $Body) { Invoke-Ecr -Method $Method -Path $Path } else { Invoke-Ecr -Method $Method -Path $Path -Body $Body }
        if ($r.Status -ne 429 -or $n -ge 20) { break }
        Start-Sleep -Seconds 5
    }
    if ($Ok -notcontains [int]$r.Status) { $t = [string]$r.Text; throw "$Method $Path -> HTTP $($r.Status) $($t.Substring(0, [Math]::Min(700, $t.Length)))" }
    return $r
}

function Get-DirectRefList {
    # Array answer or paged answer (items / nextCursor) -> flat list.
    param([string]$Path)
    $out = New-Object 'System.Collections.Generic.List[object]'; $cursor = $null
    do {
        $p = $Path; if ($cursor) { $p += $(if ($p.Contains('?')) { '&' } else { '?' }) + 'cursor=' + [uri]::EscapeDataString($cursor) }
        $j = (Invoke-DirectRefApi GET $p).Json
        $cursor = $null
        if ($null -ne $j -and $j -isnot [array] -and $null -ne $j.PSObject.Properties['items']) {
            foreach ($x in @($j.items)) { if ($null -ne $x) { $out.Add($x) } }
            if ($j.PSObject.Properties['nextCursor']) { $cursor = [string]$j.nextCursor }
        }
        else { foreach ($x in @($j | ForEach-Object { $_ })) { if ($null -ne $x) { $out.Add($x) } } }
    } while ($cursor)
    return , $out.ToArray()
}

function Get-DirectRefTemplate {
    param([string]$TemplateCode)
    $t = @((Get-DirectRefList "/api/v1/templates?limit=50&q=$TemplateCode") | Where-Object { [string]$_.code -eq $TemplateCode })
    if ($t.Count -ne 1) { throw "template $TemplateCode : found $($t.Count)" }
    $versions = Get-DirectRefList "/api/v1/templates/$($t[0].id)/versions?limit=100"
    return [pscustomobject]@{ Id = [int]$t[0].id; Versions = $versions; Current = ($versions | Where-Object { $_.status -eq 'Published' } | Sort-Object { [int]$_.id } -Descending | Select-Object -First 1) }
}

function Get-DirectRefFormulas {
    # Every formula of a version: column, row and cell scope.
    param([int]$VersionId)
    $out = New-Object 'System.Collections.Generic.List[object]'
    $st = (Invoke-DirectRefApi GET "/api/v1/template-versions/$VersionId/structure").Json
    foreach ($sh in @($st.sheets)) {
        foreach ($tb in @($sh.tables)) {
            $add = { param($Scope, $Col, $RowKey, $Expr)
                if ([string]::IsNullOrEmpty($Expr)) { return }
                $month = $null; if ($null -ne $Col -and [bool]$Col.isMonthColumn -and $null -ne $Col.monthNumber) { $month = [int]$Col.monthNumber }
                $colCode = ''; $colId = $null; if ($null -ne $Col) { $colCode = [string]$Col.code; $colId = [int]$Col.id }
                $out.Add([pscustomobject]@{ Scope = $Scope; Sheet = [string]$sh.code; Table = [string]$tb.code; TableId = [int]$tb.id; Column = $colCode; ColumnId = $colId
                        RowKey = $RowKey; Month = $month; Old = $Expr; Key = "$Scope|$($sh.code)|$($tb.code)|$colCode|$RowKey" })
            }
            foreach ($c in @($tb.columns)) { if ($null -ne $c) { & $add 'Column' $c '' ([string]$c.formulaExpression) } }
            foreach ($r in @($tb.rows)) { if ($null -ne $r) { & $add 'Row' $null ([string]$r.rowKey) ([string]$r.formulaExpression) } }
            foreach ($f in @($tb.cellFormulas)) {
                if ($null -eq $f) { continue }
                & $add 'Cell' (@($tb.columns | Where-Object { $_.id -eq $f.columnDefId }) | Select-Object -First 1) ([string]$f.rowKey) ([string]$f.expression)
            }
        }
    }
    return , $out.ToArray()
}

function Test-DirectRefUse {
    param([AllowNull()][string]$Text, [string]$SourceTemplate)
    $has = -not [string]::IsNullOrEmpty($Text) -and $Text.IndexOf($script:DirectRefRegistry, [StringComparison]::OrdinalIgnoreCase) -ge 0
    $direct = if ([string]::IsNullOrEmpty($Text)) { 0 } else { [regex]::Matches($Text, '(?i)\bDOCVALUE\s*\(\s*[''"]' + [regex]::Escape($SourceTemplate) + '[''"]').Count }
    return [pscustomobject]@{ Old = $has; Direct = $direct }
}

function Get-DirectRefVersionOn {
    # Methodology.VersionOn: the last version (published or deprecated) that started not later than the date.
    param([object[]]$Versions, [string]$Date)
    return ($Versions | Where-Object { $_.status -ne 'Draft' -and $_.effectiveFrom -and [string]::CompareOrdinal(([string]$_.effectiveFrom).Substring(0, 10), $Date) -le 0 } |
            Sort-Object @{ e = { ([string]$_.effectiveFrom).Substring(0, 10) }; Descending = $true }, @{ e = { [int]$_.id }; Descending = $true } | Select-Object -First 1)
}

function Get-DirectRefDraftAdvice {
    # A draft left by an interrupted run (or a lost reply of "create version"): the tool never publishes a draft it did not just write and check.
    param([string]$Code, [object[]]$Drafts)
    $list = @($Drafts | ForEach-Object { "$($_.versionNumber) (id $($_.id))" }) -join ', '
    return "draft version(s) $list exist. Do: open Methodologies > $Code > versions in the product, check that nobody works in the draft, delete each draft, then run the same command again with the same -OutDir (the published steps are kept and not repeated)."
}

function Get-DirectRefPeriodSpan {
    # First and last day of all periods of the projects that have a document of the template; $null without periods.
    param([string]$TemplateCode)
    $first = $null; $last = $null
    foreach ($p in @((Get-DirectRefList '/api/v1/documents?limit=200') | Where-Object { [string]$_.templateCode -eq $TemplateCode } | ForEach-Object { [int]$_.projectId } | Sort-Object -Unique)) {
        foreach ($x in @((Invoke-DirectRefApi GET "/api/v1/projects/$p/periods").Json.periods)) {
            $end = ([string]$x.periodEnd).Substring(0, 10); $start = $end.Substring(0, 8) + '01'
            if ($null -eq $first -or [string]::CompareOrdinal($start, $first) -lt 0) { $first = $start }
            if ($null -eq $last -or [string]::CompareOrdinal($end, $last) -gt 0) { $last = $end }
        }
    }
    if ($null -eq $first) { return $null }
    return [pscustomobject]@{ First = $first; Last = $last }
}

function Get-DirectRefMethodologies {
    # Methodologies whose version in force in the given periods (or a later one) still reads the composition, with refusals.
    param([string]$FirstDay, [string]$LastDay, [string]$SourceTemplate, $Refusals, [switch]$IncludeFormulaRows, $Converted = $null)
    $out = New-Object 'System.Collections.Generic.List[object]'
    foreach ($m in (Get-DirectRefList '/api/v1/methodologies')) {
        $where = "methodology $($m.code)"
        $versions = Get-DirectRefList "/api/v1/methodologies/$($m.id)/versions"
        $inUse = Get-DirectRefVersionOn -Versions $versions -Date $LastDay
        if ($null -eq $inUse) { continue }
        $use = @($inUse)
        # versions that start inside the year and later ones
        $use += @($versions | Where-Object { $_.status -ne 'Draft' -and $_.effectiveFrom -and $_.id -ne $inUse.id -and [string]::CompareOrdinal(([string]$_.effectiveFrom).Substring(0, 10), $FirstDay) -gt 0 })
        $atStart = Get-DirectRefVersionOn -Versions $versions -Date $FirstDay
        if ($null -ne $atStart -and @($use | Where-Object { $_.id -eq $atStart.id }).Count -eq 0) { $use += $atStart }
        $texts = @{}; $hits = @()
        foreach ($v in $use) {
            if ([string]$v.engine -eq 'Script') { $texts[[int]$v.id] = [string](Invoke-DirectRefApi GET "/api/v1/methodologies/$($m.id)/versions/$($v.id)/script").Json.text }
            else {
                $texts[[int]$v.id] = (@((Get-DirectRefList "/api/v1/methodologies/$($m.id)/versions/$($v.id)/formulas") | ForEach-Object { [string]$_.expression }) -join "`n")
            }
            if ((Test-DirectRefUse -Text $texts[[int]$v.id] -SourceTemplate $SourceTemplate).Old) { $hits += $v }
        }
        if ($hits.Count -eq 0) {
            # an interrupted Apply: this methodology is already converted (the text in force reads DOCVALUE of the source, no composition)
            if ($null -ne $Converted -and [string]$inUse.engine -eq 'Script' -and (Test-DirectRefUse -Text $texts[[int]$inUse.id] -SourceTemplate $SourceTemplate).Direct -gt 0) {
                $Converted.Add([pscustomobject]@{ Id = [int]$m.id; Code = [string]$m.code; Version = $inUse; Versions = $versions })
                $strayDrafts = @($versions | Where-Object { $_.status -eq 'Draft' })
                if ($strayDrafts.Count -gt 0) { $Refusals.Add((New-DirectRefRefusal 'wrongStart' (Get-DirectRefDraftAdvice -Code ([string]$m.code) -Drafts $strayDrafts) $where)) }
            }
            continue
        }
        if ($hits.Count -gt 1 -or $hits[0].id -ne $inUse.id -or $use.Count -gt 1) {
            $Refusals.Add((New-DirectRefRefusal 'wrongStart' "more than one version is in force between $FirstDay and $LastDay or later: $(@($use | ForEach-Object { "$($_.versionNumber) from $($_.effectiveFrom)" }) -join ', '); one new version would not replace them" $where))
        }
        if ([string]$inUse.engine -ne 'Script') { $Refusals.Add((New-DirectRefRefusal 'unknownShape' "version $($inUse.versionNumber) in force is of the formula engine: the product does not publish new formula versions" $where)); continue }
        $drafts = @($versions | Where-Object { $_.status -eq 'Draft' })
        if ($drafts.Count -gt 0) { $Refusals.Add((New-DirectRefRefusal 'wrongStart' (Get-DirectRefDraftAdvice -Code ([string]$m.code) -Drafts $drafts) $where)) }
        $dead = @()
        if ($IncludeFormulaRows) {
            $dead = @((Get-DirectRefList "/api/v1/methodologies/$($m.id)/versions/$($inUse.id)/formulas") | Where-Object { (Test-DirectRefUse -Text ([string]$_.expression) -SourceTemplate $SourceTemplate).Old } |
                    ForEach-Object { [pscustomobject]@{ Methodology = [string]$m.code; VersionId = [int]$inUse.id; Formula = [string]$_.code } })
        }
        $out.Add([pscustomobject]@{ Id = [int]$m.id; Code = [string]$m.code; Version = $inUse; Versions = $versions; Text = $texts[[int]$inUse.id]; DeadFormulas = $dead })
    }
    return , $out.ToArray()
}

function Get-DirectRefNextMethodologyNumber {
    param([object[]]$Versions)
    $max = 0
    foreach ($v in $Versions) { if ([string]$v.versionNumber -match '^V(\d+)$' -and [int]$Matches[1] -gt $max) { $max = [int]$Matches[1] } }
    return 'V' + ($max + 1)
}

function Get-DirectRefNextDay {
    param([string]$Date)
    return [datetime]::ParseExact($Date.Substring(0, 10), 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture).AddDays(1).ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
}

function Set-DirectRefScriptHeader {
    # The generated header names the version and its date; nothing else of the text changes.
    param([string]$Text, [string]$OldNumber, [string]$NewNumber, [string]$OldDate, [string]$NewDate)
    $t = [regex]::Replace($Text, '(?m)\A(// Methodology [A-Za-z0-9_]+, version )' + [regex]::Escape($OldNumber) + '(\r?)$', ('${1}' + $NewNumber + '${2}'))
    return [regex]::Replace($t, '(?m)\A([^\n]*\n// Effective from )' + [regex]::Escape($OldDate) + '(\r?)$', ('${1}' + $NewDate + '${2}'))
}

function New-DirectRefPlan {
    <#
    .SYNOPSIS
        Reads the stand (GET only): full before/after list and every refusal. Nothing to convert -> an empty plan without refusals.
    #>
    param([string]$TemplateCode = 'LAND_UI', [string]$SourceTemplate = 'HSE400', [Parameter(Mandatory)][string]$ExpectFromVersion, [int]$ExpectFormulas = 492, [int]$ExpectMethodologies = 5)
    $bad = New-Object 'System.Collections.Generic.List[object]'
    $tpl = Get-DirectRefTemplate -TemplateCode $TemplateCode
    if ($null -eq $tpl.Current) { throw "template $TemplateCode has no published version" }
    $all = Get-DirectRefFormulas -VersionId ([int]$tpl.Current.id)
    $old = @($all | Where-Object { (Test-DirectRefUse -Text $_.Old -SourceTemplate $SourceTemplate).Old })

    $docs = Get-DirectRefList "/api/v1/documents?limit=200"
    $land = @($docs | Where-Object { [string]$_.templateCode -eq $TemplateCode })
    $sourceDocs = @($docs | Where-Object { [string]$_.templateCode -eq $SourceTemplate })
    $projects = @($land | ForEach-Object { [int]$_.projectId } | Sort-Object -Unique)
    $first = $null; $last = $null
    foreach ($p in $projects) {
        $cal = (Invoke-DirectRefApi GET "/api/v1/projects/$p/periods").Json
        if ([string]$cal.periodKind -ne 'Monthly') { $bad.Add((New-DirectRefRefusal 'yearlyPeriod' "periods are $($cal.periodKind): a methodology in such a period has no month of HSE400 (AC-19)" "project $p")) }
        foreach ($x in @($cal.periods)) {
            $end = ([string]$x.periodEnd).Substring(0, 10)
            if ([int]$end.Substring(5, 2) -ne [int]$x.sequence -or [int]$x.periodKey % 100 -ne [int]$x.sequence) {
                $bad.Add((New-DirectRefRefusal 'yearlyPeriod' "period $($x.periodKey): sequence $($x.sequence) is not the month of its end $end" "project $p"))
            }
            $start = $end.Substring(0, 8) + '01'
            if ($null -eq $first -or [string]::CompareOrdinal($start, $first) -lt 0) { $first = $start }
            if ($null -eq $last -or [string]::CompareOrdinal($end, $last) -gt 0) { $last = $end }
        }
        $own = @($sourceDocs | Where-Object { [int]$_.projectId -eq $p })
        if ($own.Count -ne 1) { $bad.Add((New-DirectRefRefusal 'wrongStart' "$($own.Count) document(s) of $SourceTemplate in the project, exactly 1 is needed (document-move first): DOCVALUE reads the HSE400 of the own project" "project $p")) }
    }
    if ($land.Count -eq 0) { $bad.Add((New-DirectRefRefusal 'wrongStart' "no document of $TemplateCode is visible to this account")) }

    $methodologies = @(); $convertedM = New-Object 'System.Collections.Generic.List[object]'
    if ($null -ne $first) { $methodologies = Get-DirectRefMethodologies -FirstDay $first -LastDay $last -SourceTemplate $SourceTemplate -Refusals $bad -IncludeFormulaRows -Converted $convertedM }

    # Formulas: expected starting version, or the conversion is already done (then every text that remains must be DOCVALUE)
    $behind = @()
    if ($old.Count -gt 0) {
        if ([string]$tpl.Current.version -ne $ExpectFromVersion) { $bad.Add((New-DirectRefRefusal 'wrongStart' "current published version is $($tpl.Current.version), expected $ExpectFromVersion" $TemplateCode)) }
        foreach ($d in $land) { if ([string]$d.templateVersion -ne [string]$tpl.Current.version) { $bad.Add((New-DirectRefRefusal 'wrongStart' "is on version $($d.templateVersion), not on $($tpl.Current.version)" "document $($d.id)")) } }
        if ($old.Count -ne $ExpectFormulas) { $bad.Add((New-DirectRefRefusal 'countMismatch' "$($old.Count) formulas read the composition, expected $ExpectFormulas" $TemplateCode)) }
    }
    else {
        $converted = @($all | Where-Object { (Test-DirectRefUse -Text $_.Old -SourceTemplate $SourceTemplate).Direct -gt 0 })
        if ($converted.Count -ne $ExpectFormulas) { $bad.Add((New-DirectRefRefusal 'countMismatch' "version $($tpl.Current.version) reads the composition in 0 formulas and $SourceTemplate directly in $($converted.Count), expected $ExpectFormulas" $TemplateCode)) }
        $behind = @($land | Where-Object { [string]$_.templateVersion -ne [string]$tpl.Current.version })
    }
    # an interrupted Apply (k of N published): the ones already converted count toward the expected number, they are not a mismatch
    if ($methodologies.Count -gt 0 -and $methodologies.Count + $convertedM.Count -ne $ExpectMethodologies) { $bad.Add((New-DirectRefRefusal 'countMismatch' "$($methodologies.Count) methodologies read the composition in the version in force and $($convertedM.Count) are already converted (DOCVALUE), expected $ExpectMethodologies in all")) }

    $formulas = @(); $scripts = @(); $gaps = @(); $dead = @()
    if ($old.Count -gt 0 -or $methodologies.Count -gt 0) {
        $bindings = @((Get-DirectRefList '/api/v1/document-source-bindings') | Where-Object { [string]$_.code -eq $script:DirectRefBinding })
        if ($bindings.Count -ne 1 -or -not [bool]$bindings[0].readFromDocument) { $bad.Add((New-DirectRefRefusal 'wrongStart' "binding $($script:DirectRefBinding) with readFromDocument is needed as the way back (AC-7)")) }
        $meta = (Invoke-DirectRefApi GET "/api/v1/expressions/metadata?dialect=Template&templateVersionId=$($tpl.Current.id)").Json
        $prefixes = @((Get-DirectRefList '/api/v1/registries/LAND_HSE400_STREAM/rows?limit=200') | ForEach-Object { [string]$_.values.PREFIX.value })
        $indicators = @((Get-DirectRefList '/api/v1/registries/LAND_HSE400_SUBSTANCE/rows?limit=200') | ForEach-Object { [string]$_.values.INDICATOR.value })
        $cat = New-DirectRefCatalog -Sources @($meta.sources) -SourceTemplate $SourceTemplate -Prefixes $prefixes -Indicators $indicators
        foreach ($r in $cat.Refusals) { $bad.Add($r) }
        $gaps = $cat.Gaps
        foreach ($f in $old) {
            $where = "$($f.Sheet).$($f.Table).$($f.Column)$($f.RowKey)"
            if ($f.Scope -ne 'Column') { $bad.Add((New-DirectRefRefusal 'unknownShape' "$($f.Scope) formula: only column formulas are converted" $where)); continue }
            $c = Convert-DirectRefText -Text $f.Old -Dialect Formula -ColumnMonth $f.Month -Catalog $cat
            foreach ($r in $c.Refusals) { $bad.Add((New-DirectRefRefusal $r.Code $r.Detail $where)) }
            $formulas += [pscustomobject]@{ Key = $f.Key; Sheet = $f.Sheet; Table = $f.Table; Column = $f.Column; Month = $f.Month; Calls = $c.Calls; Old = $f.Old; New = $c.Text }
        }
        foreach ($m in $methodologies) {
            $where = "methodology $($m.Code) $($m.Version.versionNumber)"
            $c = Convert-DirectRefText -Text $m.Text -Dialect Script -Catalog $cat
            foreach ($r in $c.Refusals) { $bad.Add((New-DirectRefRefusal $r.Code $r.Detail $where)) }
            $from = ([string]$m.Version.effectiveFrom).Substring(0, 10); $next = Get-DirectRefNextDay $from
            if ([string]::CompareOrdinal($next, $first) -gt 0) { $bad.Add((New-DirectRefRefusal 'wrongStart' "the new version would start $next, after the first period day $first" $where)) }
            if (@($m.Versions | Where-Object { $_.effectiveFrom -and ([string]$_.effectiveFrom).Substring(0, 10) -eq $next }).Count -gt 0) { $bad.Add((New-DirectRefRefusal 'wrongStart' "another version already starts on $next" $where)) }
            $number = Get-DirectRefNextMethodologyNumber $m.Versions
            $newText = $null
            if ($null -ne $c.Text) { $newText = Set-DirectRefScriptHeader -Text $c.Text -OldNumber ([string]$m.Version.versionNumber) -NewNumber $number -OldDate $from -NewDate $next }
            $scripts += [pscustomobject]@{ MethodologyId = $m.Id; Code = $m.Code; FromVersionId = [int]$m.Version.id; FromVersion = [string]$m.Version.versionNumber; Level = [string]$m.Version.level
                NewVersion = $number; EffectiveFrom = $next; Calls = $c.Calls; Old = $m.Text; New = $newText }
            $dead += @($m.DeadFormulas)
        }
    }
    return [pscustomobject]@{
        TemplateCode = $TemplateCode; SourceTemplate = $SourceTemplate; TemplateId = $tpl.Id; Versions = $tpl.Versions; Current = $tpl.Current; AllFormulas = $all
        Formulas = $formulas; Scripts = $scripts; ConvertedMethodologies = $convertedM.ToArray(); Behind = $behind; LandDocuments = $land; Gaps = $gaps; DeadFormulas = $dead; Refusals = $bad.ToArray()
    }
}

function Get-DirectRefOldVersions {
    <# AC-11: what the other versions of the template would need. Read-only; nothing is deprecated here. #>
    param([string]$TemplateCode = 'LAND_UI', [int]$CurrentVersionId, [string]$SourceTemplate = 'HSE400')
    $tpl = Get-DirectRefTemplate -TemplateCode $TemplateCode
    foreach ($v in @($tpl.Versions | Where-Object { [int]$_.id -ne $CurrentVersionId } | Sort-Object { [int]$_.id })) {
        $refs = @((Get-DirectRefFormulas -VersionId ([int]$v.id)) | Where-Object { (Test-DirectRefUse -Text $_.Old -SourceTemplate $SourceTemplate).Old })
        if ($refs.Count -eq 0) { continue }
        $literal = @($refs | Where-Object { $null -ne $_.Month -and $_.Old -match "COMPOSITION',\s*\[Period\]\.Year,\s*$($_.Month)," }).Count
        $sequence = @($refs | Where-Object { $_.Old -match "COMPOSITION',\s*\[Period\]\.Year,\s*\[Period\]\.Sequence," }).Count
        [pscustomobject]@{ VersionId = [int]$v.id; Version = [string]$v.version; Status = [string]$v.status; Formulas = $refs.Count; MonthLiteral = $literal; PeriodSequence = $sequence; Other = $refs.Count - $literal - $sequence
            Need = $(if ($v.status -eq 'Draft') { 'draft: delete or convert' } else { 'published: deprecate (or a converted clone); sequence form only with monthly periods' }) }
    }
}

function Get-DirectRefLeftovers {
    <# Texts in force that still read the composition: the template version and the methodology versions of its documents' periods. #>
    param([string]$TemplateCode = 'LAND_UI', [string]$SourceTemplate = 'HSE400', [Parameter(Mandatory)][int]$VersionId)
    $left = New-Object 'System.Collections.Generic.List[string]'
    foreach ($f in (Get-DirectRefFormulas -VersionId $VersionId)) { if ((Test-DirectRefUse -Text $f.Old -SourceTemplate $SourceTemplate).Old) { $left.Add("formula $($f.Key)") } }
    $span = Get-DirectRefPeriodSpan -TemplateCode $TemplateCode
    if ($null -ne $span) {
        $ignore = New-Object 'System.Collections.Generic.List[object]'
        foreach ($m in (Get-DirectRefMethodologies -FirstDay $span.First -LastDay $span.Last -SourceTemplate $SourceTemplate -Refusals $ignore)) { $left.Add("script $($m.Code) $($m.Version.versionNumber)") }
    }
    return $left.ToArray()
}

function Publish-DirectRefMethodology {
    param([int]$MethodologyId, [string]$Code, [int]$DraftId, [string]$EffectiveFrom, [string]$Reason)
    $null = Invoke-DirectRefApi POST "/api/v1/methodologies/$MethodologyId/versions/$DraftId/publish" @{ changeReason = $Reason; effectiveFrom = $EffectiveFrom }
    Write-Host "  published $Code version id $DraftId from $EffectiveFrom"
}

function New-DirectRefMethodologyDraft {
    # Clone of $FromVersionId with $Text as the script; returns the draft id. Diagnostics -> stop, the draft is left for review.
    param([int]$MethodologyId, [string]$Code, [int]$FromVersionId, [string]$Number, [string]$Level, [string]$Text)
    $id = [int](Invoke-DirectRefApi POST "/api/v1/methodologies/$MethodologyId/versions" @{ versionNumber = $Number; copyFromVersionId = $FromVersionId; level = $Level }).Json.id
    $hash = [string](Invoke-DirectRefApi GET "/api/v1/methodologies/$MethodologyId/versions/$id/script").Json.hash
    $saved = (Invoke-DirectRefApi PUT "/api/v1/methodologies/$MethodologyId/versions/$id/script" @{ text = $Text; expectedHash = $hash }).Json
    if (@($saved.diagnostics).Count -gt 0) { throw "script of $Code $Number (draft $id) has $(@($saved.diagnostics).Count) diagnostic(s): $(@($saved.diagnostics | ForEach-Object { "$($_.code) L$($_.line) $($_.message)" }) -join '; '). The draft is left for review." }
    if ([string]$saved.text -cne $Text) { throw "saved script of $Code $Number (draft $id) differs from the plan (leftover). The draft is left for review." }
    return $id
}

function Move-DirectRefDocuments {
    # migrate-version per project (the template version is a property of project x template): dry run of ALL projects first.
    param([object[]]$Documents, [int]$TargetVersionId)
    $byProject = @($Documents | Group-Object { [int]$_.projectId })
    foreach ($g in $byProject) {
        $doc = $g.Group[0]
        $dry = (Invoke-DirectRefApi POST "/api/v1/documents/$($doc.id)/migrate-version" @{ targetVersionId = $TargetVersionId; mode = 'Safe'; dryRun = $true }).Json
        $why = @()
        if (-not [bool]$dry.canApply) { $why += 'canApply=false' }
        foreach ($n in 'lostValues', 'guardedValues', 'lockedSheetsAffected', 'lostFormulaOverrides', 'lockedOverridesLost', 'mappingsUnmapped') { if ($dry.PSObject.Properties[$n] -and [long]$dry.$n -ne 0) { $why += "$n=$($dry.$n)" } }
        if (@($dry.refusals | Where-Object { $_ }).Count -gt 0) { $why += "refusals: $(@($dry.refusals) -join ',')" }
        if ($why.Count -gt 0) { throw "migrate-version dry run of document $($doc.id) (project $($g.Name)) -> version id $TargetVersionId stops: $($why -join '; '). Nothing is migrated, nothing is reopened." }
        Write-Host "  dry run project $($g.Name): canApply, locked sheets carried $($dry.lockedSheetsCarried)"
    }
    foreach ($g in $byProject) {
        $r = Invoke-DirectRefApi POST "/api/v1/documents/$($g.Group[0].id)/migrate-version" @{ targetVersionId = $TargetVersionId; mode = 'Safe'; dryRun = $false; async = $true } @(200, 202)
        if ($r.Status -eq 202) { $null = Wait-EcrJob -JobId ([string]$r.Json.jobId) }
        Write-Host "  project $($g.Name): documents $(@($g.Group | ForEach-Object { $_.id }) -join ', ') -> version id $TargetVersionId"
    }
}

function Assert-DirectRefNoRefusals {
    param($Plan)
    if (@($Plan.Refusals).Count -gt 0) { throw ("STOP, $(@($Plan.Refusals).Count) refusal(s), nothing is written:`n" + (@($Plan.Refusals | ForEach-Object { "  [$($_.Code)] $($_.Where): $($_.Detail)" }) -join "`n")) }
}

function Invoke-DirectRefApply {
    <#
    .SYNOPSIS
        Template draft + methodology drafts (reversible) -> checks -> publish -> migrate -> leftovers check. Second run: 0 writes.
    .PARAMETER AsPublisher / AsAuthor  script blocks that switch the API session (four eyes: the publisher of a methodology is not its author).
    .PARAMETER PriorState  apply-state.json of an interrupted run in the same folder.
    .PARAMETER OnState  receives the state after every published step, so a stopped run still knows what it did.
    #>
    param([Parameter(Mandatory)]$Plan, [Parameter(Mandatory)][string]$NewVersion, [Parameter(Mandatory)][string]$Stand, [string]$Reason = 'hse400-direct-ref (P-1130-HSE400-DIRECT): HSE400 is read directly (DOCVALUE); values unchanged',
        [scriptblock]$AsPublisher, [scriptblock]$AsAuthor, [scriptblock]$OnState, $PriorState = $null)
    Assert-DirectRefNoRefusals $Plan
    if ($null -ne $PriorState -and [string]$PriorState.Stand -ine $Stand) { throw "the state file of the earlier run belongs to stand '$($PriorState.Stand)', this run is on '$Stand'. Use the folder of this stand. Nothing is written." }
    $state = [pscustomobject]@{ Stand = $Stand; Recovered = 0; TemplateCode = $Plan.TemplateCode; SourceTemplate = $Plan.SourceTemplate; FromVersionId = [int]$Plan.Current.id; FromVersion = [string]$Plan.Current.version; ToVersionId = $null; ToVersion = $null
        Documents = @($Plan.LandDocuments | ForEach-Object { [pscustomobject]@{ id = [int]$_.id; projectId = [int]$_.projectId } }); Methodologies = @() }
    $formulas = @($Plan.Formulas); $scripts = @($Plan.Scripts)
    if ($formulas.Count -eq 0 -and @($Plan.Behind).Count -gt 0) {
        # the converted version is already published (stopped run, or Apply after Rollback): the way back is the version the documents are on
        $from = @($Plan.Behind | ForEach-Object { [string]$_.templateVersion } | Sort-Object -Unique)
        $fromVersion = @($Plan.Versions | Where-Object { [string]$_.version -eq $from[0] })
        if ($from.Count -ne 1 -or $fromVersion.Count -ne 1) { throw "documents behind $($Plan.Current.version) are on $($from -join ', '): one version is needed as the way back. Nothing is written." }
        $state.FromVersionId = [int]$fromVersion[0].id; $state.FromVersion = $from[0]
        $state.ToVersionId = [int]$Plan.Current.id; $state.ToVersion = [string]$Plan.Current.version
    }
    if ($null -ne $PriorState) {
        # an interrupted run is continued: what it has published stays in the state, otherwise the way back would be lost
        $state.Methodologies = @($PriorState.Methodologies | Where-Object { $null -ne $_ })
        if ($formulas.Count -eq 0 -and $null -ne $PriorState.ToVersionId) { foreach ($n in 'FromVersionId', 'FromVersion', 'ToVersionId', 'ToVersion') { $state.$n = $PriorState.$n } }
    }
    # Methodologies already converted by an earlier run whose state was lost (a reply lost after the publish, no state file): rebuild their way back from the stand
    foreach ($c in @($Plan.ConvertedMethodologies)) {
        if ($null -eq $c -or @($state.Methodologies | Where-Object { [int]$_.MethodologyId -eq [int]$c.Id }).Count -gt 0) { continue }
        $inDate = ([string]$c.Version.effectiveFrom).Substring(0, 10)
        $prev = Get-DirectRefVersionOn -Versions @($c.Versions | Where-Object { [int]$_.id -ne [int]$c.Version.id }) -Date $inDate
        $prevText = if ($null -ne $prev -and [string]$prev.engine -eq 'Script') { [string](Invoke-DirectRefApi GET "/api/v1/methodologies/$($c.Id)/versions/$($prev.id)/script").Json.text } else { '' }
        if (-not (Test-DirectRefUse -Text $prevText -SourceTemplate $Plan.SourceTemplate).Old) { Write-Host "  $($c.Code) $($c.Version.versionNumber) reads DOCVALUE but no earlier version with the composition is found: no way back is recorded for it"; continue }
        $state.Methodologies = @($state.Methodologies) + [pscustomobject]@{ MethodologyId = $c.Id; Code = $c.Code; Level = [string]$c.Version.level; FromVersionId = [int]$prev.id; FromVersion = [string]$prev.versionNumber
            ToVersionId = [int]$c.Version.id; ToVersion = [string]$c.Version.versionNumber; EffectiveFrom = $inDate }
        $state.Recovered++
        Write-Host "  $($c.Code): already converted ($($c.Version.versionNumber) in force), its way back ($($prev.versionNumber)) is added to the state"
    }
    if ($formulas.Count -eq 0 -and $scripts.Count -eq 0 -and @($Plan.Behind).Count -eq 0) { Write-Host 'Nothing to convert: 0 writes.'; return $state }   # the state of an empty run is never saved over the earlier one
    if ($formulas.Count -gt 0) {
        $taken = @($Plan.Versions | Where-Object { [string]$_.version -eq $NewVersion })
        if ($taken.Count -gt 0) { throw "version $NewVersion of $($Plan.TemplateCode) already exists (id $($taken[0].id), $($taken[0].status)): an interrupted run? Delete that draft or name another -NewVersion. Nothing is written." }
    }

    # 1. drafts (nothing in force changes)
    $draft = $null
    if ($formulas.Count -gt 0) {
        $draft = [int](Invoke-DirectRefApi POST "/api/v1/template-versions/$($Plan.Current.id)/clone" @{ newVersion = $NewVersion }).Json.versionId
        $byKey = @{}; foreach ($f in (Get-DirectRefFormulas -VersionId $draft)) { $byKey[$f.Key] = $f }
        foreach ($f in $formulas) {
            $d = $byKey[$f.Key]
            if ($null -eq $d -or $d.Old -cne $f.Old) { throw "draft $draft : formula $($f.Key) differs from version $($Plan.Current.version). The draft is left for review." }
            $null = Invoke-DirectRefApi PUT "/api/v1/template-versions/$draft/tables/$($d.TableId)/formulas/column/$($d.ColumnId)" @{ dialect = 'Template'; expression = $f.New }
        }
        $want = @{}; foreach ($f in $Plan.AllFormulas) { $want[$f.Key] = $f.Old }; foreach ($f in $formulas) { $want[$f.Key] = $f.New }
        $after = Get-DirectRefFormulas -VersionId $draft
        $diff = @($after | Where-Object { -not $want.ContainsKey($_.Key) -or $want[$_.Key] -cne $_.Old } | ForEach-Object { $_.Key })
        if ($diff.Count -gt 0 -or @($after).Count -ne $want.Count) { throw "draft $draft is not the plan (leftover or foreign change, $($diff.Count) formula(s), $(@($after).Count) of $($want.Count)): $(@($diff | Select-Object -First 10) -join '; '). Publish is not done; the draft is left for review." }
        Write-Host "  draft $NewVersion (id $draft): $($formulas.Count) formulas converted, all others unchanged"
    }
    $drafts = @()
    foreach ($s in $scripts) {
        $id = New-DirectRefMethodologyDraft -MethodologyId $s.MethodologyId -Code $s.Code -FromVersionId $s.FromVersionId -Number $s.NewVersion -Level $s.Level -Text $s.New
        $drafts += [pscustomobject]@{ MethodologyId = $s.MethodologyId; Code = $s.Code; Level = $s.Level; FromVersionId = $s.FromVersionId; FromVersion = $s.FromVersion; ToVersionId = $id; ToVersion = $s.NewVersion; EffectiveFrom = $s.EffectiveFrom }
    }

    # 2. publish (methodologies first, so that the scripts in force read DOCVALUE by the time the documents move; the golden cases of a publish do NOT
    #    prove DOCVALUE - they hold the values stored in them, and documents still on the old template version read the same numbers either way;
    #    the proof is the parity compare of the window)
    if ($AsPublisher) { & $AsPublisher }
    foreach ($d in $drafts) {
        Publish-DirectRefMethodology -MethodologyId $d.MethodologyId -Code $d.Code -DraftId $d.ToVersionId -EffectiveFrom $d.EffectiveFrom -Reason $Reason
        $state.Methodologies = @($state.Methodologies | Where-Object { [int]$_.MethodologyId -ne [int]$d.MethodologyId }) + $d
        if ($OnState) { & $OnState $state }
    }
    if ($null -ne $draft) {
        $null = Invoke-DirectRefApi POST "/api/v1/template-versions/$draft/publish" @{ reason = $Reason }
        $state.ToVersionId = $draft; $state.ToVersion = $NewVersion
        Write-Host "  published $($Plan.TemplateCode) $NewVersion (id $draft)"
        if ($OnState) { & $OnState $state }
    }
    if ($AsAuthor) { & $AsAuthor }

    # 3. documents
    $target = if ($null -ne $draft) { $draft } else { [int]$Plan.Current.id }
    $move = @(if ($null -ne $draft) { $Plan.LandDocuments } else { $Plan.Behind })
    if ($move.Count -gt 0) { Move-DirectRefDocuments -Documents $move -TargetVersionId $target }

    # 4. leftovers
    $left = @(Get-DirectRefLeftovers -TemplateCode $Plan.TemplateCode -SourceTemplate $Plan.SourceTemplate -VersionId $target)
    if ($left.Count -gt 0) { throw "leftovers after Apply: $($left -join '; '). See README, rollback." }
    $targetName = if ($null -ne $draft) { $NewVersion } else { [string]$Plan.Current.version }
    $off = @((Get-DirectRefList '/api/v1/documents?limit=200') | Where-Object { [string]$_.templateCode -eq $Plan.TemplateCode -and [string]$_.templateVersion -ne $targetName })
    if ($off.Count -gt 0) { throw "after Apply $($off.Count) document(s) of $($Plan.TemplateCode) are not on version ${targetName}: $(@($off | ForEach-Object { "$($_.id) ($($_.templateVersion))" }) -join ', '). The migration did not finish for them: check the job, run Apply again with the same -OutDir." }
    return $state
}

function Invoke-DirectRefRollback {
    <#
    .SYNOPSIS
        Way back after Apply, from its state file: old scripts in force again as NEW versions, documents back to the old version.
        Needs: the old template version Published, the binding row with readFromDocument and the composition registry (all kept until P4).
    #>
    param([Parameter(Mandatory)]$State, [Parameter(Mandatory)][string]$Stand, [switch]$PreviewOnly, [string]$Reason = 'hse400-direct-ref rollback: the text before the conversion', [scriptblock]$AsPublisher, [scriptblock]$AsAuthor)
    if ([string]::IsNullOrEmpty([string]$State.Stand)) { throw 'the state file has no stand stamp (server/database): written by an older tool or by hand. Nothing is written.' }
    if ([string]$State.Stand -ine $Stand) { throw "the state file belongs to stand '$($State.Stand)', this run is on '$Stand'. Nothing is written." }
    $span = Get-DirectRefPeriodSpan -TemplateCode $State.TemplateCode
    if ($null -eq $span) { throw "no periods found for the documents of $($State.TemplateCode): the date guard cannot be checked. Nothing is written." }
    $tpl = Get-DirectRefTemplate -TemplateCode $State.TemplateCode
    $old = @($tpl.Versions | Where-Object { [int]$_.id -eq [int]$State.FromVersionId })
    if ($old.Count -ne 1 -or $old[0].status -ne 'Published') { throw "rollback needs version id $($State.FromVersionId) ($($State.FromVersion)) Published; it is $(@($old | ForEach-Object { $_.status }) -join ',')" }
    $b = @((Get-DirectRefList '/api/v1/document-source-bindings') | Where-Object { [string]$_.code -eq $script:DirectRefBinding })
    if ($b.Count -ne 1 -or -not [bool]$b[0].readFromDocument) { throw "rollback needs the binding $($script:DirectRefBinding) with readFromDocument" }
    $null = Invoke-DirectRefApi GET "/api/v1/registries/$($script:DirectRefRegistry)/rows?limit=1"
    $plan = @()
    foreach ($m in @($State.Methodologies)) {
        $versions = Get-DirectRefList "/api/v1/methodologies/$($m.MethodologyId)/versions"
        $now = Get-DirectRefVersionOn -Versions $versions -Date '9999-12-31'
        $src = @($versions | Where-Object { [int]$_.id -eq [int]$m.FromVersionId })
        $text = [string](Invoke-DirectRefApi GET "/api/v1/methodologies/$($m.MethodologyId)/versions/$($m.FromVersionId)/script").Json.text
        if ([int]$now.id -ne [int]$m.ToVersionId) {
            # an interrupted Rollback is resumed: the version in force may already be the old text under a later number
            $nowText = if ([string]$now.engine -eq 'Script') { [string](Invoke-DirectRefApi GET "/api/v1/methodologies/$($m.MethodologyId)/versions/$($now.id)/script").Json.text } else { $null }
            $already = Set-DirectRefScriptHeader -Text $text -OldNumber ([string]$m.FromVersion) -NewNumber ([string]$now.versionNumber) -OldDate ([string]$src[0].effectiveFrom).Substring(0, 10) -NewDate ([string]$now.effectiveFrom).Substring(0, 10)
            if ($null -ne $nowText -and $nowText -ceq $already) { Write-Host "  $($m.Code): version $($now.versionNumber) in force already has the old text: skipped"; continue }
            throw "rollback of $($m.Code): version $($now.versionNumber) (id $($now.id)) is in force, not the converted $($m.ToVersion) (id $($m.ToVersionId)) and not the old text: resolve by hand"
        }
        $drafts = @($versions | Where-Object { $_.status -eq 'Draft' })
        if ($drafts.Count -gt 0) { throw "rollback of $($m.Code): $(Get-DirectRefDraftAdvice -Code ([string]$m.Code) -Drafts $drafts)" }
        $number = Get-DirectRefNextMethodologyNumber $versions; $from = Get-DirectRefNextDay ([string]$now.effectiveFrom)
        if ([string]::CompareOrdinal($from, $span.First) -gt 0) { throw "rollback of $($m.Code): the old text would start $from, after the first period day $($span.First). Nothing is written." }
        $text = Set-DirectRefScriptHeader -Text $text -OldNumber ([string]$m.FromVersion) -NewNumber $number -OldDate ([string]$src[0].effectiveFrom).Substring(0, 10) -NewDate $from
        $plan += [pscustomobject]@{ Methodology = $m; Number = $number; From = $from; Text = $text }
    }
    $land = @((Get-DirectRefList '/api/v1/documents?limit=200') | Where-Object { [string]$_.templateCode -eq [string]$State.TemplateCode })
    # only the converted version is moved back; a document on any other version is foreign (the one already on the old version is a resumed run)
    $foreign = @($land | Where-Object { [string]$_.templateVersion -ne [string]$State.FromVersion -and [string]$_.templateVersion -ne [string]$State.ToVersion })
    if ($foreign.Count -gt 0) { throw "rollback: document(s) $(@($foreign | ForEach-Object { "$($_.id) ($($_.templateVersion))" }) -join ', ') are neither on the converted version $($State.ToVersion) nor on $($State.FromVersion): resolve by hand. Nothing is written." }
    $docs = @($land | Where-Object { [string]$_.templateVersion -ne [string]$State.FromVersion })
    foreach ($p in $plan) { Write-Host "  $($p.Methodology.Code): $($p.Number) = text of $($p.Methodology.FromVersion), from $($p.From)" }
    Write-Host "  documents back to $($State.FromVersion): $(@($docs | ForEach-Object { $_.id }) -join ', ')"
    if ($PreviewOnly) { return $plan }
    $ids = @{}
    foreach ($p in $plan) { $ids[[int]$p.Methodology.MethodologyId] = New-DirectRefMethodologyDraft -MethodologyId $p.Methodology.MethodologyId -Code $p.Methodology.Code -FromVersionId $p.Methodology.FromVersionId -Number $p.Number -Level $p.Methodology.Level -Text $p.Text }
    if ($AsPublisher) { & $AsPublisher }
    foreach ($p in $plan) { Publish-DirectRefMethodology -MethodologyId $p.Methodology.MethodologyId -Code $p.Methodology.Code -DraftId $ids[[int]$p.Methodology.MethodologyId] -EffectiveFrom $p.From -Reason $Reason }
    if ($AsAuthor) { & $AsAuthor }
    if ($docs.Count -gt 0) { Move-DirectRefDocuments -Documents $docs -TargetVersionId ([int]$State.FromVersionId) }
    return $plan
}

# ---------------------------------------------------------------- parity

function Assert-DirectRefDatabase {
    param([string]$Database, [switch]$AllowLive)
    if ($Database -notmatch '^EcrLand[A-Za-z0-9_]*$') { throw "database '$Database': only EcrLand* (never ECR, FLERT, EcrLegacyProd)" }
    if ($Database -eq 'EcrLandUi' -and -not $AllowLive) { throw "database EcrLandUi is the live stand: -AllowLive is needed" }
}

$script:DirectRefLivePort = 5094   # the live Land stand (EcrLandUi), see tools/land: the rehearsal copies run on other ports

function Assert-DirectRefStandPort {
    <#
    .SYNOPSIS
        The API does not name its database and the repo has no helper that asks the process behind a port, so -Database is only a declaration.
        The live port therefore needs -AllowLive and the live database name whatever -Database says: a copy name cannot be declared against live.
    #>
    param([Parameter(Mandatory)][string]$BaseUrl, [string]$Database, [switch]$AllowLive)
    $port = ([uri]$BaseUrl).Port
    if ($port -ne $script:DirectRefLivePort) { return }
    if (-not $AllowLive) { throw "port $port is the live stand (EcrLandUi): -AllowLive is needed whatever -Database says. Nothing is written." }
    if ($Database -cne 'EcrLandUi') { throw "port $port is the live stand: -Database must be EcrLandUi, got '$Database'. Nothing is written." }
}

function Assert-DirectRefCaptureComplete {
    param([Parameter(Mandatory)][hashtable]$Capture, [Parameter(Mandatory)][string]$Side, [Parameter(Mandatory)][string[]]$Names)
    $missing = @($Names | Where-Object { -not $Capture.ContainsKey($_) })
    if ($missing.Count -gt 0) { throw "capture '$Side': dataset(s) $($missing -join ', ') missing (older capture or damaged folder): capture again, nothing is compared." }
}

function Get-DirectRefRecalcVerdict {
    <#
    .SYNOPSIS
        Did the recalculation after the conversion happen? Runs (K = document|period, V = run id|finished at) before and after.
        An open period (not approved, not closed) whose current run is the same before and after was NOT recalculated: that is a failure,
        not parity. Approved and closed periods are not recomputed by design.
    #>
    param([Parameter(Mandatory)][object[]]$BeforeRuns, [Parameter(Mandatory)][object[]]$AfterRuns, [object[]]$BeforeApproval = @(), [object[]]$BeforeStates = @())
    if (@($BeforeRuns | Where-Object { $_ }).Count -eq 0) { throw 'no runs before: there is nothing to say about the recalculation' }
    $after = @{}; foreach ($r in $AfterRuns) { if ($null -ne $r) { $after[[string]$r.K] = [string]$r.V } }
    $approved = @{}
    foreach ($a in $BeforeApproval) { if ($null -ne $a -and ([string]$a.V) -like '2|*') { $approved[(([string]$a.K) -split '\|')[0..1] -join '|'] = $true } }
    $closed = @{}
    foreach ($s in $BeforeStates) { if ($null -ne $s -and ([string]$s.V) -notin '1', '2') { $closed[[string]$s.K] = $true } }
    $recomputed = @(); $notRecomputed = @(); $byDesign = @()
    foreach ($r in $BeforeRuns) {
        if ($null -eq $r) { continue }
        $k = [string]$r.K
        if ($approved.ContainsKey($k) -or $closed.ContainsKey($k)) { $byDesign += $k; continue }
        if ($after.ContainsKey($k) -and $after[$k] -cne [string]$r.V) { $recomputed += $k } else { $notRecomputed += $k }
    }
    return [pscustomobject]@{ Open = $recomputed.Count + $notRecomputed.Count; Recomputed = $recomputed; NotRecomputed = $notRecomputed; ByDesign = $byDesign; Ok = ($notRecomputed.Count -eq 0) }
}

function Compare-DirectRefCapture {
    <# Before / After: dataset name -> rows { K; V }. Returns { Dataset; Kind (changed|missing|extra); Key; Before; After }. #>
    param([Parameter(Mandatory)][hashtable]$Before, [Parameter(Mandatory)][hashtable]$After)
    foreach ($name in @(@($Before.Keys) + @($After.Keys) | Sort-Object -Unique)) {
        if ($name -in 'results', 'cells' -and @($Before[$name]).Count -eq 0) { throw "dataset $name is empty before: nothing is compared" }
        if (-not $Before.ContainsKey($name) -or -not $After.ContainsKey($name)) { throw "dataset $name is missing on one side" }
        $b = @{}; foreach ($r in @($Before[$name])) { if ($null -ne $r) { if ($b.ContainsKey($r.K)) { throw "dataset ${name}: key $($r.K) twice before" }; $b[$r.K] = [string]$r.V } }
        $seen = @{}
        foreach ($r in @($After[$name])) {
            if ($null -eq $r) { continue }
            if ($seen.ContainsKey($r.K)) { throw "dataset ${name}: key $($r.K) twice after" }
            $seen[$r.K] = $true
            if (-not $b.ContainsKey($r.K)) { [pscustomobject]@{ Dataset = $name; Kind = 'extra'; Key = $r.K; Before = $null; After = [string]$r.V } }
            elseif ($b[$r.K] -cne [string]$r.V) { [pscustomobject]@{ Dataset = $name; Kind = 'changed'; Key = $r.K; Before = $b[$r.K]; After = [string]$r.V } }
        }
        foreach ($k in $b.Keys) { if (-not $seen.ContainsKey($k)) { [pscustomobject]@{ Dataset = $name; Kind = 'missing'; Key = $k; Before = $b[$k]; After = $null } } }
    }
}
