using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Fresh install: <c>Set-ServiceEnvironmentVariable</c> of <c>tools/deploy-ecr.ps1</c> must not write an
/// empty REG_MULTI_SZ entry into <c>Services\&lt;service&gt;\Environment</c>.
/// </summary>
/// <remarks>
/// Found by the CI job <c>msi-service-start (windows)</c> (PR #1452, run 50861744069): with no
/// <c>Environment</c> value yet, <c>$existing = if ($prop) { @(...) } else { @() }</c> unrolls <c>@()</c> to
/// <c>$null</c>, the merge kept that <c>$null</c> as an empty first entry, and SCM stops reading the block at
/// the first empty string, so EcrApi got no variables and crashed with "connection string not set".
/// The subject is the real script functions (cut out by the parser, <see cref="DeployScriptHarness"/>); the
/// registry cmdlets are replaced by in-memory stubs, so the path is exactly the one deploy-ecr.ps1 takes.
/// Runs in pwsh (Linux CI) and in Windows PowerShell 5.1 (Windows without pwsh).
/// Mutation: drop the null/empty filter in <c>Merge-ServiceEnvironmentEntry</c> -> <c>fresh.*</c> and
/// <c>broken.*</c> are red.
/// </remarks>
public sealed class DeployServiceEnvironmentEmptyEntryTests
{
    private const string Body = """
        $script:current = $null
        function Test-Path { $true }
        function Get-ItemProperty { $script:current }
        function Set-ItemProperty { param($Path, $Name, $Value, $Type) $script:current = [pscustomobject]@{ Environment = [string[]] @($Value) } }
        function Out-Env([string] $key) {
            $entries = @($script:current.Environment)
            "$key.count=$($entries.Count)"
            "$key.empty=$(@($entries | Where-Object { -not $_ }).Count)"
            "$key.joined=$($entries -join '|')"
        }

        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_ConnectionStrings__Ecr' -Value 'Server=x'
        Out-Env 'fresh1'
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ASPNETCORE_URLS' -Value 'http://+:5000'
        Out-Env 'fresh2'

        # An install already written by the defective version: the next deploy heals it.
        $script:current = [pscustomobject]@{ Environment = [string[]] @('', 'ECR_ConnectionStrings__Ecr=Server=old') }
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_ConnectionStrings__Ecr' -Value 'Server=new'
        Out-Env 'broken'

        # Other entries stay; the same name is replaced.
        $script:current = [pscustomobject]@{ Environment = [string[]] @('OTHER=1', 'ASPNETCORE_URLS=http://+:1') }
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ASPNETCORE_URLS' -Value 'http://+:5000'
        Out-Env 'existing'
        """;

    private static readonly Lazy<Dictionary<string, string>> Results =
        new(() => DeployScriptHarness.Run(["Merge-ServiceEnvironmentEntry", "Set-ServiceEnvironmentVariable"], Body));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("fresh1.count", "1")]
    [InlineData("fresh1.empty", "0")]
    [InlineData("fresh1.joined", "ECR_ConnectionStrings__Ecr=Server=x")]
    [InlineData("fresh2.count", "2")]
    [InlineData("fresh2.empty", "0")]
    [InlineData("fresh2.joined", "ECR_ConnectionStrings__Ecr=Server=x|ASPNETCORE_URLS=http://+:5000")]
    [InlineData("broken.count", "1")]
    [InlineData("broken.empty", "0")]
    [InlineData("broken.joined", "ECR_ConnectionStrings__Ecr=Server=new")]
    [InlineData("existing.joined", "OTHER=1|ASPNETCORE_URLS=http://+:5000")]
    public void Service_environment_has_no_empty_entries(string key, string expected)
        => Assert.Equal(expected, DeployScriptHarness.Value(Results.Value, key));
}
