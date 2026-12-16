# tools/tests/HeavyNightly-Lib.Tests.ps1
# heavy-data-nightly: pure helpers of tools/heavy/Invoke-HeavyNightly.ps1 - protected database names, forbidden live windows,
# flag lines for hourly (over limit, failed, >30 % worse than the previous night), tsv round trip.
Describe 'HeavyNightly library' {
    BeforeAll {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $root 'tools/heavy/HeavyNightly-Lib.ps1')
        function Get-Rejection([scriptblock]$Block) {
            try { & $Block; return $null } catch { return $_.Exception.Message }
        }
    }
    It 'refuses every database that is not an EcrNightly copy' {
        foreach ($n in 'ECR', 'EcrLandUi', 'FLERT', 'EcrLegacyProd', 'EcrDev', 'EcrNightly-x', 'master') {
            (Get-Rejection { Assert-NightlyDbName $n }) -match 'REFUSED' | Should -Be $true
        }
        (Get-Rejection { Assert-NightlyDbName 'EcrNightlyHeavy' }) | Should -Be $null
    }
    It 'knows the live-forbidden windows 02:00-02:45 and 03:15-04:15' {
        Get-NightlyForbiddenWindow ([datetime]'2026-12-14 02:30') | Should -Be '02:00-02:45'
        Get-NightlyForbiddenWindow ([datetime]'2026-12-14 03:15') | Should -Be '03:15-04:15'
        Get-NightlyForbiddenWindow ([datetime]'2026-12-14 04:14') | Should -Be '03:15-04:15'
        Get-NightlyForbiddenWindow ([datetime]'2026-12-14 04:15') | Should -Be $null
        Get-NightlyForbiddenWindow ([datetime]'2026-12-14 02:45') | Should -Be $null
        Get-NightlyForbiddenWindow ([datetime]'2026-12-14 12:00') | Should -Be $null
    }
    It 'flags a metric over its limit in the hourly format' {
        $rows = @([pscustomobject]@{ Metric = 'pi_sync'; Seconds = 950.0; Status = 'OK' })
        $f = @(Get-NightlyFlags -Rows $rows -Limits (Get-NightlyDefaultLimits))
        $f.Count | Should -Be 1
        $f[0] | Should -Be ('НІЧ: pi_sync 950 > 900')
    }
    It 'flags more than 30 percent worse than the previous night, not 30 percent or less, not sub-second noise' {
        $lim = Get-NightlyDefaultLimits
        $prev = @([pscustomobject]@{ Metric = 'recalc_93'; Seconds = 100.0; Status = 'OK' }, [pscustomobject]@{ Metric = 'open_doc'; Seconds = 0.5; Status = 'OK' })
        $worse = @([pscustomobject]@{ Metric = 'recalc_93'; Seconds = 131.0; Status = 'OK' })
        @(Get-NightlyFlags -Rows $worse -Previous $prev -Limits $lim).Count | Should -Be 1
        $ok = @([pscustomobject]@{ Metric = 'recalc_93'; Seconds = 129.0; Status = 'OK' })
        @(Get-NightlyFlags -Rows $ok -Previous $prev -Limits $lim).Count | Should -Be 0
        $noise = @([pscustomobject]@{ Metric = 'open_doc'; Seconds = 0.9; Status = 'OK' })
        @(Get-NightlyFlags -Rows $noise -Previous $prev -Limits $lim).Count | Should -Be 0
    }
    It 'flags a failed metric and a lowered limit (test run)' {
        $bad = @([pscustomobject]@{ Metric = 'report'; Seconds = $null; Status = 'HTTP 500' })
        @(Get-NightlyFlags -Rows $bad -Limits (Get-NightlyDefaultLimits)).Count | Should -Be 1
        $lim = Get-NightlyDefaultLimits; $lim['open_doc'] = 0.001
        $f = @(Get-NightlyFlags -Rows @([pscustomobject]@{ Metric = 'open_doc'; Seconds = 1.2; Status = 'OK' }) -Limits $lim)
        $f[0] | Should -Be 'НІЧ: open_doc 1.2 > 0'
    }
    It 'picks the stream to sync from data: the largest active stream with a source, not a fixed id' {
        $s = @(
            [pscustomobject]@{ Id = 16; Code = 'A'; IsActive = 1; DataSourceId = 2; Rows = 500 },
            [pscustomobject]@{ Id = 20; Code = 'B'; IsActive = 1; DataSourceId = 2; Rows = 9000 },
            [pscustomobject]@{ Id = 21; Code = 'C'; IsActive = 0; DataSourceId = 2; Rows = 99999 },
            [pscustomobject]@{ Id = 22; Code = 'D'; IsActive = 1; DataSourceId = $null; Rows = 50000 },
            [pscustomobject]@{ Id = 19; Code = 'E'; IsActive = 1; DataSourceId = 2; Rows = 9000 }
        )
        (Select-NightlyStream -Streams $s).Id | Should -Be 19
        (Select-NightlyStream -Streams $s -Code 'A').Id | Should -Be 16
        (Get-Rejection { Select-NightlyStream -Streams $s -Code 'C' }) -match 'no active stream' | Should -Be $true
        (Get-Rejection { Select-NightlyStream -Streams @() }) -match 'no active stream' | Should -Be $true
    }
    It 'round-trips the tsv and picks the previous night, not the same day' {
        $dir = Join-Path ([IO.Path]::GetTempPath()) ('hn-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory $dir | Out-Null
        try {
            $rows = @([pscustomobject]@{ Metric = 'pi_sync'; Seconds = 12.5; Status = 'OK'; Detail = 'a' }, [pscustomobject]@{ Metric = 'report'; Seconds = $null; Status = 'HTTP 500'; Detail = 'b' })
            Write-NightlyTsv -Path (Join-Path $dir '2026-12-12.tsv') -Rows $rows -Limits (Get-NightlyDefaultLimits)
            Write-NightlyTsv -Path (Join-Path $dir '2026-12-13.tsv') -Rows $rows -Limits (Get-NightlyDefaultLimits)
            $back = Read-NightlyTsv (Join-Path $dir '2026-12-12.tsv')
            $back.Count | Should -Be 2
            $back[0].Seconds | Should -Be 12.5
            $back[1].Seconds | Should -Be $null
            (Split-Path (Get-NightlyPreviousFile -Dir $dir -Today '2026-12-13') -Leaf) | Should -Be '2026-12-12.tsv'
            Get-NightlyPreviousFile -Dir $dir -Today '2026-12-12' | Should -Be $null
        }
        finally { Remove-Item $dir -Recurse -Force }
    }
}
