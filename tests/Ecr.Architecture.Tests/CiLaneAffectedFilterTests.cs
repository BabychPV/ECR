using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ci-lane-test-filter (23.12): the manual short CI run takes an explicit list of test classes (<c>filter</c>, `A|B`).
/// The repository is public, so the text of the input must never reach a shell: only [A-Za-z0-9_.|] is accepted, it travels
/// in the environment variable <c>ECR_LANE_FILTER</c>, and the run counts tests per class (0 tests is red).
/// </summary>
/// <remarks>
/// Subject: the real functions of <c>tools/ci-lane-affected.ps1</c> (cut out by the parser, as in
/// <see cref="DeployScriptHarness"/>) and the text of <c>ci.yml</c>. Mutation: widen the regex of <c>Assert-LaneFilter</c> to
/// allow `;` - the `bad_*` keys go red; put <c>${{ inputs.filter }}</c> into a <c>run:</c> line - the workflow test goes red.
/// </remarks>
public sealed class CiLaneAffectedFilterTests
{
    private const string Body = """
        function Try-Filter([string] $key, [string] $text) {
            try { $r = @(Assert-LaneFilter $text); Write-Output ("{0}=ok:{1}" -f $key, ($r -join ',')) }
            catch { Write-Output ("{0}=rejected" -f $key) }
        }
        Try-Filter 'two' 'ClassA|ClassB'
        Try-Filter 'dotted' 'Ecr.Architecture.Tests.CiPipelineTests'
        Try-Filter 'empty' ''
        Try-Filter 'bad_semicolon' 'A;rm'
        Try-Filter 'bad_subshell' 'A|$(id)'
        Try-Filter 'bad_space' 'A B'
        Try-Filter 'bad_quote' 'A"B'
        Try-Filter 'bad_backtick' ('A' + [char]96 + 'B')
        Try-Filter 'bad_newline' ('A' + [char]10 + 'B')
        Try-Filter 'bad_ampersand' 'A&B'
        Try-Filter 'bad_digit_start' '1A'
        Try-Filter 'bad_pipe_only' '||'
        Write-Output ('f_short=' + (Get-LaneClassFilter 'Foo'))
        Write-Output ('f_dotted=' + (Get-LaneClassFilter 'Ns.Foo'))

        $dir = Join-Path ([System.IO.Path]::GetTempPath()) ('ecr-trx-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $trx = '<?xml version="1.0" encoding="utf-8"?><TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>' +
            '<UnitTestResult testId="1" outcome="Passed"/><UnitTestResult testId="2" outcome="Failed"/><UnitTestResult testId="3" outcome="Passed"/></Results>' +
            '<TestDefinitions><UnitTest id="1"><TestMethod className="Ns.Foo"/></UnitTest><UnitTest id="2"><TestMethod className="Ns.Foo"/></UnitTest>' +
            '<UnitTest id="3"><TestMethod className="Ns.FooBar"/></UnitTest></TestDefinitions></TestRun>'
        [System.IO.File]::WriteAllText((Join-Path $dir 'a.trx'), $trx)
        $counts = Get-TrxClassCounts $dir
        $foo = Get-RequestedClassTotal $counts 'Foo'
        $none = Get-RequestedClassTotal $counts 'Baz'
        Write-Output ('foo_total=' + $foo.Total)
        Write-Output ('foo_failed=' + $foo.Failed)
        Write-Output ('baz_total=' + $none.Total)
        Remove-Item -LiteralPath $dir -Recurse -Force
        """;

    private static readonly Lazy<Dictionary<string, string>> Results = new(() => DeployScriptHarness.Run(
        ["Assert-LaneFilter", "Get-LaneClassFilter", "Get-TrxClassCounts", "Get-RequestedClassTotal"], Body, "ci-lane-affected.ps1"));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("two", "ok:ClassA,ClassB")]
    [InlineData("dotted", "ok:Ecr.Architecture.Tests.CiPipelineTests")]
    [InlineData("empty", "ok:")]
    [InlineData("bad_semicolon", "rejected")]
    [InlineData("bad_subshell", "rejected")]
    [InlineData("bad_space", "rejected")]
    [InlineData("bad_quote", "rejected")]
    [InlineData("bad_backtick", "rejected")]
    [InlineData("bad_newline", "rejected")]
    [InlineData("bad_ampersand", "rejected")]
    [InlineData("bad_digit_start", "rejected")]
    [InlineData("bad_pipe_only", "rejected")]
    public void The_filter_text_accepts_only_class_names(string key, string expected) =>
        Assert.Equal(expected, DeployScriptHarness.Value(Results.Value, key));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("f_short", "FullyQualifiedName~.Foo.")]
    [InlineData("f_dotted", "FullyQualifiedName~Ns.Foo.")]
    [InlineData("foo_total", "2")]
    [InlineData("foo_failed", "1")]
    [InlineData("baz_total", "0")]
    public void A_class_is_matched_between_dots_and_tests_are_counted_per_class(string key, string expected) =>
        Assert.Equal(expected, DeployScriptHarness.Value(Results.Value, key));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_workflow_hands_the_filter_over_through_the_environment_only()
    {
        var lines = File.ReadAllLines(Path.Combine(SourceTree.Root, ".github", "workflows", "ci.yml"));
        var uses = lines.Where(l => l.Contains("inputs.filter", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(uses);
        Assert.All(uses, l => Assert.StartsWith("ECR_LANE_FILTER:", l.TrimStart(), StringComparison.Ordinal));
        Assert.Contains(lines, l => l.TrimStart().StartsWith("filter:", StringComparison.Ordinal));
    }
}
