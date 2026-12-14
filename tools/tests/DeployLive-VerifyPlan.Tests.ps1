# tools/tests/DeployLive-VerifyPlan.Tests.ps1
# fx-live-tools-hardcode (14.12): Deploy-Live verify discovers documents / periods / sheets from the API and the live kit
# has no user path or data id. Fake API, parameterised over the current stand and another one with different ids (AC-U).
Describe 'Deploy-Live verify plan' {
    BeforeAll {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        $live = Join-Path $root 'tools/live'
        . (Join-Path $live 'DeployLive-Lib.ps1')
        function New-FakeApi($Stand) {
            $map = @{}
            $map['/api/v1/projects'] = @{ items = @(foreach ($p in $Stand.Projects) { @{ id = $p.Id; status = $p.Status; currentPeriodId = $p.CurId } }) }
            foreach ($p in $Stand.Projects) {
                $map["/api/v1/projects/$($p.Id)/periods"] = @{ periods = @(foreach ($k in $p.Periods) { @{ id = $k - 200000; periodKey = $k; state = 'Open' } }) }
                $map["/api/v1/documents?projectId=$($p.Id)&limit=200"] = @{ items = @(foreach ($d in $p.Docs) { @{ id = $d } }) }
            }
            { param([string]$Path) $o = if ($Path -match '/documents/(\d+)/tables\?') { @{ tables = @(foreach ($s in $Stand.Sheets) { @{ sheetDefId = $s; tableInstanceId = 1 } }) } } else { $map[$Path] }; if ($null -ne $o) { ConvertTo-Json $o -Depth 8 | ConvertFrom-Json } }.GetNewClosure()
        }
        $script:Stands = @(
            @{ Name = 'current'; Projects = @(@{ Id = 1; Status = 'Active'; CurId = 202611 - 200000; Periods = @(202601, 202611); Docs = @(96, 98, 93) }); Sheets = 350..369; Tables = 0
               Docs = @(96, 98, 93); Period = 202611; Year = 202601; Issues = 96 },
            @{ Name = 'other'; Projects = @(@{ Id = 7; Status = 'Active'; CurId = 202703 - 200000; Periods = @(202701, 202703); Docs = @(5001, 5002) }, @{ Id = 8; Status = 'Archived'; CurId = 0; Periods = @(202601); Docs = @(9) }); Sheets = 10..12; Tables = 0
               Docs = @(5001, 5002); Period = 202703; Year = 202701; Issues = 5001 })
    }

    It 'plan of each stand: documents, current period, year period, sheets come from the API' {
      foreach ($Idx in 0, 1) {
        $st = $script:Stands[$Idx]
        $plan = Get-DeployVerifyPlan (New-FakeApi $st)
        ($plan.Documents -join ',') | Should -Be ($st.Docs -join ',')
        $plan.PeriodKey | Should -Be $st.Period
        $plan.YearPeriodKey | Should -Be $st.Year
        $plan.IssuesDocumentId | Should -Be $st.Issues
        ($plan.SheetDefIds -join ',') | Should -Be ($st.Sheets -join ',')
      }
    }

    It 'keys of each stand mention only discovered ids, and no id of the other stand' {
      foreach ($pair in @(@(0, 1), @(1, 0))) {
        $Idx = $pair[0]; $Other = $pair[1]
        $st = $script:Stands[$Idx]
        $keys = Get-DeployVerifyKeys (Get-DeployVerifyPlan (New-FakeApi $st))
        ($keys -contains "/api/v1/documents/$($st.Issues)/header") | Should -Be $true
        ($keys -contains "/api/v1/documents/summary?periodKey=$($st.Period)") | Should -Be $true
        ($keys -contains "/api/v1/projects/$($st.Projects[0].Id)/periods") | Should -Be $true
        foreach ($d in $script:Stands[$Other].Docs) { ($keys -contains "/api/v1/documents/$d") | Should -Be $false }
      }
    }

    It 'kit has no user path and no data ids' {
        foreach ($f in 'Deploy-Live.ps1', 'Start-LiveApp.ps1', 'DeployLive-Lib.ps1') {
            $t = [IO.File]::ReadAllText((Join-Path $live $f))
            $t | Should -Not -Match ([regex]::Escape('C:' + [char]92 + 'Users' + [char]92))
            $t | Should -Not -Match 'documents/(96|98|93)\b'
            $t | Should -Not -Match 'periodKey=2026\d\d'
            $t | Should -Not -Match '350\.\.369'
        }
    }

    It 'dotnet candidates come from LOCALAPPDATA / Program Files, never a literal user' {
        $c = Get-DeployDotnetExeCandidates 'X:\Local' 'X:\own\dotnet.exe' 'X:\PF'
        $c[0] | Should -Be 'X:\own\dotnet.exe'
        ($c -contains ([IO.Path]::Combine('X:\Local', 'Microsoft', 'dotnet', 'dotnet.exe'))) | Should -Be $true
        ($c -contains ([IO.Path]::Combine('X:\PF', 'dotnet', 'dotnet.exe'))) | Should -Be $true
    }
}
