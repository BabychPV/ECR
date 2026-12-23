using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// <c>tools/perf/user-load.ps1</c>: the functions of the script itself and its <c>-DryRun</c> (no database, no network).
/// </summary>
/// <remarks>All values are made up. Every case is a defect met in a real run of the tool.</remarks>
public sealed class UserLoadToolTests
{
    private const string Script = "perf/user-load.ps1";

    /// <summary>Windows PowerShell 5.1 passes a JSON array on as ONE object: 1 document of 50 was seen.</summary>
    [Fact]
    public void A_json_array_gives_its_items_not_one_array()
    {
        var r = DeployScriptHarness.Run(["ConvertFrom-JsonItems"], """
            "two=$(@(ConvertFrom-JsonItems '[{"id":1},{"id":2}]').Count)"
            "one=$(@(ConvertFrom-JsonItems '[{"id":1}]').Count)"
            "none=$(@(ConvertFrom-JsonItems '[]').Count)"
            """, Script);

        Assert.Equal("2", r["two"]);
        Assert.Equal("1", r["one"]);
        Assert.Equal("0", r["none"]);
    }

    /// <summary>Without its own folder as the working one the application starts without <c>appsettings.json</c>.</summary>
    [Fact]
    public void The_application_starts_in_its_own_folder()
    {
        var r = DeployScriptHarness.Run(["Get-AppStartArguments"], """
            $dir = Join-Path ([IO.Path]::GetTempPath()) ('user load ' + [guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory $dir | Out-Null
            $dll = Join-Path $dir 'App.dll'; Set-Content $dll 'x'
            $a = Get-AppStartArguments $dll (Join-Path $dir 'app.log')
            "same=$($a.WorkingDirectory -eq (Get-Item $dir).FullName)"
            "quoted=$($a.ArgumentList -eq ('"' + (Get-Item $dll).FullName + '"'))"
            $exe = Join-Path $dir 'App.exe'; Set-Content $exe 'x'
            $b = Get-AppStartArguments $exe (Join-Path $dir 'app.log')
            "exe=$($b.FilePath -eq (Get-Item $exe).FullName -and -not $b.ContainsKey('ArgumentList'))"
            Remove-Item $dir -Recurse -Force
            """, Script);

        Assert.Equal("True", r["exe"]);
        Assert.Equal("True", r["same"]);
        Assert.Equal("True", r["quoted"]);
    }

    /// <summary>«25,50» was read as 2550 users; a count is digits only and has an upper bound that is a parameter.</summary>
    [Fact]
    public void A_count_of_users_is_digits_only_and_bounded()
    {
        var r = DeployScriptHarness.Run([], """
            $out = Join-Path ([IO.Path]::GetTempPath()) ('user-load-' + [guid]::NewGuid().ToString('N'))
            function Try-Run([hashtable] $p) {
                try { & $Deploy -DryRun -Database scratch -ConfirmCopy -DurationSeconds 1 -OutDir $out @p 6>$null | Out-Null; 'ran' } catch { $_.Exception.Message -replace '=', ':' } }
            "comma=$(Try-Run @{ Users = '25,50' })"
            "list=$(Try-Run @{ Users = 25, 50 })"
            "many=$(Try-Run @{ Users = 21; MaxUsers = 20 })"
            "fits=$(Try-Run @{ Users = 20; MaxUsers = 20 })"
            if (Test-Path $out) { Remove-Item $out -Recurse -Force }
            """, Script);

        Assert.Contains("-Users", r["comma"], StringComparison.Ordinal);
        Assert.Contains("-Users", r["list"], StringComparison.Ordinal);
        Assert.Contains("-MaxUsers", r["many"], StringComparison.Ordinal);
        Assert.Equal("ran", r["fits"]);
    }

    /// <summary>Fewer targets than asked for: a refusal that says how many and what to do; the switch allows it.</summary>
    [Fact]
    public void Fewer_targets_than_asked_for_are_refused()
    {
        var r = DeployScriptHarness.Run(["Assert-Targets"], """
            function T($found, $patch, $wanted, $share, $allow) { try { Assert-Targets $found $patch $wanted $share $allow 3>$null; 'ok' } catch { $_.Exception.Message } }
            "few=$(T 1 1 50 0.5 $false)"
            "allowed=$(T 1 1 50 0.5 $true)"
            "enough=$(T 50 1 50 0.5 $false)"
            "nopatch=$(T 50 0 50 0.5 $false)"
            "readonly=$(T 50 0 50 0 $false)"
            "none=$(T 0 0 50 0 $true)"
            """, Script);

        Assert.Contains("1 of 50", r["few"], StringComparison.Ordinal);
        Assert.Contains("-AllowFewerTargets", r["few"], StringComparison.Ordinal);
        Assert.Contains("-AllowFewerTargets", r["nopatch"], StringComparison.Ordinal);
        Assert.Equal("ok", r["allowed"]);
        Assert.Equal("ok", r["enough"]);
        Assert.Equal("ok", r["readonly"]);
        Assert.NotEqual("ok", r["none"]);
    }

    /// <summary>Three bad health answers IN A ROW or a busy processor for the whole window stop the run; anything less does not.</summary>
    [Fact]
    public void The_guard_stops_on_three_bad_answers_in_a_row_or_a_long_busy_processor()
    {
        var r = DeployScriptHarness.Run(["New-Guard", "Update-Guard"], """
            function Feed($steps) { $g = New-Guard 1000 3 90 60; $at = 0
                foreach ($s in $steps) { $why = Update-Guard $g $s[0] $s[1] $at; if ($why) { return "$at $why" }; $at += 10 }
                'never' }
            $ok = , @(50, 10); $fail = , @(-1, 10); $slow = , @(1001, 10); $busy = , @(50, 91); $unknown = , @($null, $null)
            "fail=$(Feed ($ok + $fail + $fail + $fail))"
            "slow=$(Feed ($slow + $fail + $slow))"
            "broken=$(Feed ($fail + $fail + $ok + $fail + $fail + $ok))"
            "busy=$(Feed ($busy * 7))"
            "busyshort=$(Feed ($busy * 6 + $ok + $busy * 6))"
            "unknown=$(Feed ($unknown * 20))"
            """, Script);

        Assert.StartsWith("30 ", r["fail"], StringComparison.Ordinal);
        Assert.StartsWith("20 ", r["slow"], StringComparison.Ordinal);
        Assert.Equal("never", r["broken"]);
        Assert.StartsWith("60 ", r["busy"], StringComparison.Ordinal);
        Assert.Equal("never", r["busyshort"]);
        Assert.Equal("never", r["unknown"]);
    }

    /// <summary>A stopped run ends early, still writes its report with the reason, and has an exit code of its own.</summary>
    [Fact]
    public void A_stopped_run_still_writes_its_report()
    {
        var r = DeployScriptHarness.Run([], """
            $out = Join-Path ([IO.Path]::GetTempPath()) ('user-load-' + [guid]::NewGuid().ToString('N'))
            & $Deploy -DryRun -DryRunFault HealthFails -Database scratch -ConfirmCopy -Users 5 -DurationSeconds 60 -OutDir $out 6>$null | Out-Null
            "code=$LASTEXITCODE"
            $j = Get-Content -Raw (Get-ChildItem $out -Filter 'user-load-*.json').FullName | ConvertFrom-Json
            "early=$($j.wallSeconds -lt 30)"
            "why=$($j.stopped)"
            "counted=$($j.iterations -ge 0 -and @($j.steps).Count -gt 0)"
            "memory=$(@($j.memory).Count -gt 0 -and $j.memory[0].samples -ge 2 -and $j.memory[0].maxMb -gt 0)"
            "text=$((Get-Content -Raw (Get-ChildItem $out -Filter 'user-load-*.md').FullName).Contains('STOPPED'))"
            Remove-Item $out -Recurse -Force
            """, Script);

        Assert.Equal("3", r["code"]);
        Assert.Equal("True", r["early"]);
        Assert.Contains("health", r["why"], StringComparison.Ordinal);
        Assert.Equal("True", r["counted"]);
        Assert.Equal("True", r["memory"]);
        Assert.Equal("True", r["text"]);
    }

    /// <summary>Memory of a process: the growth is counted between the first and the last quarter after the ramp, not from the start.</summary>
    [Fact]
    public void Memory_growth_leaves_out_the_ramp()
    {
        var r = DeployScriptHarness.Run(["Get-MemorySummary"], """
            function S($values) { $at = 0; $l = @(); foreach ($v in $values) { $l += [pscustomobject]@{ at = $at; name = 'app'; mb = $v }; $at += 10 }; , $l }
            $steady = Get-MemorySummary (S (100, 300, 500, 500, 510, 490, 500, 505, 495, 500)) 20
            $leak = Get-MemorySummary (S (100, 300, 500, 550, 600, 650, 700, 750, 800, 850)) 20
            "steady=$([math]::Abs($steady[0].growthMb) -le 10)"
            "leak=$($leak[0].growthMb -ge 250)"
            "max=$($leak[0].maxMb)"
            """, Script);

        Assert.Equal("True", r["steady"]);
        Assert.Equal("True", r["leak"]);
        Assert.Equal("850", r["max"]);
    }

    /// <summary>An active source, a schedule, a channel or mail settings of the copy: refused by name, with the statement that turns them off.</summary>
    [Fact]
    public void A_copy_that_reaches_sources_or_mail_is_refused()
    {
        var r = DeployScriptHarness.Run(["Assert-NothingOutside"], """
            function Rows($n) { $i = 0; foreach ($w in 'ext.DataSource', 'ext.CollectionSchedule', 'sys_ecr.NotificationChannel', 'sys_ecr.SmtpSettings') {
                [pscustomobject]@{ What = $w; Switch = 'IsEnabled'; Number = $n[$i] }; $i++ } }
            function T($rows) { try { Assert-NothingOutside $rows 'scratch' 'now'; 'ok' } catch { $_.Exception.Message -replace '=', ':' } }
            "off=$(T @(Rows @(0, 0, 0, 0)))"
            "source=$(T @(Rows @(2, 0, 0, 0)))"
            "schedule=$(T @(Rows @(0, 1, 0, 0)))"
            "channel=$(T @(Rows @(0, 0, 1, 0)))"
            "mail=$(T @(Rows @(0, 0, 0, 1)))"
            "unread=$(T @())"
            """, Script);

        Assert.Equal("ok", r["off"]);
        Assert.Contains("ext.DataSource (2)", r["source"], StringComparison.Ordinal);
        Assert.Contains("UPDATE ext.DataSource SET", r["source"], StringComparison.Ordinal);
        Assert.Contains("ext.CollectionSchedule (1)", r["schedule"], StringComparison.Ordinal);
        Assert.Contains("sys_ecr.NotificationChannel (1)", r["channel"], StringComparison.Ordinal);
        Assert.Contains("sys_ecr.SmtpSettings (1)", r["mail"], StringComparison.Ordinal);
        Assert.DoesNotContain("ext.DataSource", r["mail"], StringComparison.Ordinal);
        Assert.NotEqual("ok", r["unread"]);
    }

    /// <summary>The database and the address were checked by name; settings passed on to the application can't replace them.</summary>
    [Fact]
    public void Settings_for_the_application_cannot_change_the_database_or_the_address()
    {
        var r = DeployScriptHarness.Run(["Assert-AppEnv"], """
            function T($name) { try { Assert-AppEnv @{ $name = 'x' }; 'ok' } catch { 'refused' } }
            "base=$(T 'ECR_ConnectionStrings__Ecr')"
            "url=$(T 'ASPNETCORE_URLS')"
            "mail=$(T 'ECR_Smtp__Host')"
            "other=$(T 'ECR_Jobs__Queue__Workers')"
            """, Script);

        Assert.Equal("refused", r["base"]);
        Assert.Equal("refused", r["url"]);
        Assert.Equal("refused", r["mail"]);
        Assert.Equal("ok", r["other"]);
    }
}
