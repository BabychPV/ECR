using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary><c>tools/copy-harmless.ps1</c>: a restored copy can neither send a message nor read a real source.</summary>
/// <remarks>All values are made up. An application started on a copy had sent a message, because one switch had been forgotten.</remarks>
public sealed class CopyHarmlessToolTests
{
    private const string Script = "copy-harmless.ps1";

    /// <summary>Every switch is counted and turned off; one that is left out of either statement is red.</summary>
    [Fact]
    public void Mail_channels_schedules_sources_and_alert_flags_are_counted_and_turned_off()
    {
        var r = DeployScriptHarness.Run(["Get-CountSql", "Get-OffSql"], """
            . ([scriptblock]::Create($ast.Find({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and "$($n.Left)" -eq '$switches' }, $true).Extent.Text))
            $count = Get-CountSql $switches; $off = Get-OffSql $switches
            foreach ($t in 'sys_ecr.SmtpSettings', 'sys_ecr.NotificationChannel', 'ext.CollectionSchedule', 'ext.DataSource', 'sec.[User]') {
                "count $t=$($count.Contains("FROM $t WHERE"))"
                "off $t=$($off.Contains("UPDATE $t SET"))" }
            "alerts=$($off.Contains('SET ReceivesAlerts '))"
            """, Script);

        Assert.Equal(11, r.Count);
        Assert.All(r, p => Assert.True(p.Value == "True", p.Key));
    }

    /// <summary>Only a copy: a protected name is refused whatever the pattern, another name until the pattern says that it is a copy.</summary>
    [Fact]
    public void Only_a_copy_is_changed()
    {
        var r = DeployScriptHarness.Run(["Assert-Copy"], """
            function T($name, $pattern) { try { Assert-Copy $name $pattern; 'ok' } catch { 'refused' } }
            "copy=$(T 'EcrScratch_x' '^EcrScratch')"
            "other=$(T 'Production' '^EcrScratch')"
            "named=$(T 'Production' '^Production$')"
            "protected=$(T 'EcrLandUi' '.')"
            "case=$(T 'ecrlandui' '.')"
            """, Script);

        Assert.Equal("ok", r["copy"]);
        Assert.Equal("refused", r["other"]);
        Assert.Equal("ok", r["named"]);
        Assert.Equal("refused", r["protected"]);
        Assert.Equal("refused", r["case"]);
    }

    /// <summary>What is still on is named with its number and with what to do; an incomplete answer is a refusal, not «all off».</summary>
    [Fact]
    public void What_is_still_on_is_named_and_refused()
    {
        var r = DeployScriptHarness.Run(["Assert-Off"], """
            function T($numbers) { $rows = @($numbers | ForEach-Object { [pscustomobject]@{ What = "t$_"; Number = $_ } })
                try { Assert-Off $rows 3 'scratch'; 'ok' } catch { $_.Exception.Message -replace '=', ':' } }
            "off=$(T @(0, 0, 0))"
            "on=$(T @(0, 2, 7))"
            "short=$(T @(0, 0))"
            """, Script);

        Assert.Equal("ok", r["off"]);
        Assert.Contains("t2 (2), t7 (7)", r["on"], StringComparison.Ordinal);
        Assert.Contains("copy-harmless.ps1", r["on"], StringComparison.Ordinal);
        Assert.Contains("could not be read", r["short"], StringComparison.Ordinal);
    }
}
