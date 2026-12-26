using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// F205: step 2 of <c>deploy-ecr.ps1</c> refreshes the statistics of the settings tables after its last script. What stays old is named together
/// with the command to run by hand, and nothing of it stops the update.
/// </summary>
/// <remarks>The real function of the script (<see cref="DeployScriptHarness"/>), without SQL; its query runs in <c>SettingsStatisticsAfterUpdateTests</c>.</remarks>
public sealed class DeploySettingsStatisticsTests
{
    private const string Body = """
        $Database = 'EcrDb'
        $script:warnings = @()
        $script:answer = $null
        function Write-Warning { param([string] $Message) $script:warnings += $Message }
        function Write-Host { param($Object, $ForegroundColor) $script:said = [string] $Object }
        function Get-SettingsStatisticsQuery { return 'the query' }
        function Invoke-DeployQuery {
            param([string] $TargetDb, [string] $Query)
            $script:asked = "$TargetDb/$Query"
            if ($script:answer -is [string]) { throw $script:answer }
            if ($null -eq $script:answer) { return $null }
            return , $script:answer
        }
        function Out-Run([string] $key, $answer) {
            $script:answer = $answer; $script:warnings = @(); $script:said = ''
            $thrown = $false
            try { Update-SettingsStatistics } catch { $thrown = $true }
            $text = $script:warnings -join ' '
            "$key.thrown=$thrown"
            "$key.warnings=$($script:warnings.Count)"
            "$key.byHand=$($text.Contains('UPDATE STATISTICS'))"
            "$key.names=$($text.Contains('cfg.Busy') -and $text.Contains('1222') -and $text.Contains('cfg.Late') -and -not $text.Contains('cfg.Good'))"
            "$key.done=$($script:said -replace '[^0-9]', '')"
            "$key.says=$($text.Contains('Msg 1222') -and -not $text.Contains('the query'))"
        }
        Out-Run 'allDone' @('done|cfg.Good', 'done|cfg.Better')
        Out-Run 'partly' @('done|cfg.Good', 'failed|cfg.Busy|1222', 'left|cfg.Late')
        Out-Run 'nothing' @()
        Out-Run 'broken' "sqlcmd answered 1: the query`nMsg 1222"
        Out-Run 'whatIf' $null
        "asked=$($script:asked)"
        """;

    private static readonly Lazy<Dictionary<string, string>> Results = new(() => DeployScriptHarness.Run(["Update-SettingsStatistics"], Body));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("allDone", "0", "False", "2")]
    [InlineData("partly", "1", "True", "1")]
    [InlineData("nothing", "0", "False", "0")]
    [InlineData("broken", "1", "True", "")]
    [InlineData("whatIf", "0", "False", "")]
    public void The_update_goes_on_and_says_which_statistics_stayed_old(string key, string warnings, string byHand, string done)
    {
        Assert.Equal("False", DeployScriptHarness.Value(Results.Value, $"{key}.thrown"));
        Assert.Equal(warnings, DeployScriptHarness.Value(Results.Value, $"{key}.warnings"));
        Assert.Equal(byHand, DeployScriptHarness.Value(Results.Value, $"{key}.byHand"));
        Assert.Equal(done, DeployScriptHarness.Value(Results.Value, $"{key}.done"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_warning_names_the_tables_and_the_error()
    {
        Assert.Equal("True", DeployScriptHarness.Value(Results.Value, "partly.names"));
        Assert.Equal("EcrDb/the query", DeployScriptHarness.Value(Results.Value, "asked"));
    }

    /// <summary>The error of the server is what the administrator needs; the text of the query, thirty lines of it, would hide it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void A_refused_query_is_reported_by_its_error_and_not_by_its_text()
        => Assert.Equal("True", DeployScriptHarness.Value(Results.Value, "broken.says"));

    /// <summary>After the last script (an index made later would change what is read) and before the stamp that says step 2 has ended.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_statistics_are_refreshed_after_the_last_script_and_before_the_stamp()
    {
        var script = File.ReadAllText(Path.Combine(SourceTree.Root, "tools", "deploy-ecr.ps1"));

        var lastScript = script.LastIndexOf("Invoke-DeploySql -TargetDb $Database -File", StringComparison.Ordinal);
        var refresh = script.IndexOf("        Update-SettingsStatistics", StringComparison.Ordinal);
        var stamp = script.IndexOf("$releaseLiteral = $schemaRelease", StringComparison.Ordinal);

        Assert.True(refresh > 0, "step 2 does not refresh the statistics of the settings tables");
        Assert.True(lastScript > 0 && lastScript < refresh, "the statistics are refreshed before the last script");
        Assert.True(refresh < stamp, "the statistics are refreshed after the stamp of step 2");
    }
}
