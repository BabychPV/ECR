# tools/tests/Cell-ExpectedValue.Tests.ps1
# Scripts that write cells send the value they have read (`expected`) and stop on a conflict instead of repeating the save.
# No network and no database: the API is a fake. Set-up is in BeforeAll (CI: Pester 5 on pwsh/Linux; also Pester 3.4).
Describe 'cell writes of the scripts' {
    BeforeAll {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $root 'tools/land/EcrApi.ps1')
        . (Join-Path $root 'tools/land/LandStaleValues.Lib.ps1')

        # Only this function of the builder: the script itself needs a stand.
        $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'tools/land/Build-LandTemplate.ps1'), [ref]$null, [ref]$null)
        $patchRows = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Patch-Rows' }, $true)
        . ([scriptblock]::Create($patchRows.Extent.Text))

        function Log { param($text) }
        function ConvertTo-Answer { param([int]$Status, [string]$Text) return [pscustomobject]@{ Status = $Status; Text = $Text; Headers = @{}; Json = ($Text | ConvertFrom-Json) } }
        function Api { param($Method, $Path) return (ConvertTo-Answer 200 $script:Slice) }
        function Invoke-Ecr {
            param([string]$Method, [string]$Path, $Body = $null, [hashtable]$Headers = @{})
            $script:Sent += , ($Body | ConvertTo-Json -Depth 9 -Compress | ConvertFrom-Json)
            return $script:Answer
        }
        function New-Rows {
            return @(
                @{ rowKey = 'A'; baseVersion = 'v1'; cells = @(@{ columnCode = 'M11'; value = 5 }) },
                @{ rowKey = 'B'; baseVersion = 'v2'; cells = @(@{ columnCode = 'M11'; value = 6 }) })
        }
        function Get-Thrown { param([scriptblock]$Action) try { [void](& $Action) } catch { return $_.Exception.Message } return '' }

        $script:Slice = '{"rows":[{"rowKey":"A","rowVersion":"v1","cells":{"M11":"0.1000000000000001"}},{"rowKey":"B","rowVersion":"v2","cells":{}}]}'
        $script:Conflict = '{"errorCode":"ECR-CELL-0409","conflicts":[{"rowKey":"B","columnCode":"M11","yourValue":6,"theirValue":"777"}]}'
    }

    It 'the value read goes along exactly, an empty cell as null, a new row without it' {
        $rows = @(New-Rows) + @(, @{ rowKey = 'N'; baseVersion = $null; cells = @(@{ columnCode = 'M11'; value = 7 }) })
        Add-EcrExpectedValue -Rows $rows -Slice ($script:Slice | ConvertFrom-Json)
        if ($rows[0].cells[0].expected.value -cne '0.1000000000000001') { throw 'value' }
        if (-not $rows[1].cells[0].ContainsKey('expected') -or $null -ne $rows[1].cells[0].expected.value) { throw 'empty cell' }
        if ($rows[2].cells[0].ContainsKey('expected')) { throw 'new row' }
    }

    It 'builder: sends the value; a conflict stops it, names the cell and is not repeated row by row' {
        $script:Sent = @(); $script:Answer = ConvertTo-Answer 200 '{}'
        if ((Patch-Rows 1 202601 2 (New-Rows) 'T') -ne 2) { throw 'rows written' }
        if ($script:Sent[0].rows[0].cells[0].expected.value -cne '0.1000000000000001') { throw 'expected' }

        $script:Sent = @(); $script:Answer = ConvertTo-Answer 409 $script:Conflict
        $message = Get-Thrown { Patch-Rows 1 202601 2 (New-Rows) 'T' }
        if ($message -notlike '*B/M11*' -or $message -like '*777*') { throw "message: $message" }
        if ($message -notlike '*0 row(s) of this table and the tables before it*' -or $message -notlike '*REPLACES*') { throw "what is written: $message" }
        if ($script:Sent.Count -ne 1) { throw "requests: $($script:Sent.Count)" }
    }

    It 'move of values: sends the value; a conflict stops it, names the cell and is not repeated row by row' {
        $script:Sent = @(); $script:Answer = ConvertTo-Answer 200 '{}'
        $rows = New-Object System.Collections.Generic.List[object]
        foreach ($r in (New-Rows)) { $rows.Add($r) }
        $send = { Send-LandStaleRows -DocumentId 1 -PeriodKey 202601 -TableInstanceId 2 -Rows $rows -Slice ($script:Slice | ConvertFrom-Json) -ChunkRows 40 -PaceSeconds 0 }
        [void](& $send)
        if ($script:Sent[0].rows[0].cells[0].expected.value -cne '0.1000000000000001') { throw 'expected' }

        $script:Sent = @(); $script:Answer = ConvertTo-Answer 409 $script:Conflict
        $message = Get-Thrown $send
        if ($message -notlike '*B/M11*' -or $message -like '*777*') { throw "message: $message" }
        if ($script:Sent.Count -ne 1) { throw "requests: $($script:Sent.Count)" }
    }

    It 'every script that writes cells of existing rows sends the value' {
        # These only create rows (baseVersion is always null) or write cells of the opened month.
        $exempt = 'Load-Hse401Document.ps1', '06-land-data.ps1', 'smoke.ps1'
        $silent = @(Get-ChildItem (Join-Path $root 'tools') -Recurse -Filter *.ps1 |
                Where-Object { $_.Name -notlike '*.Tests.ps1' -and $exempt -notcontains $_.Name } |
                Where-Object { $t = [IO.File]::ReadAllText($_.FullName); $t -match "origin\s*=\s*'UserEdit'" -and $t -notmatch 'Add-EcrExpectedValue|\bexpected\s*=' } |
                ForEach-Object { $_.Name })
        if ($silent.Count -gt 0) { throw "without expected: $($silent -join ', ')" }
    }
}
