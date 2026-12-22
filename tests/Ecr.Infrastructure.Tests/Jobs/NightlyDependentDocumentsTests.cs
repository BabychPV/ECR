using Ecr.Application.Calculations.RegistryReads;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-nightly-dependent-docs: a changed registry or methodology wakes only the documents that depend on it; whatever is not known
/// counts as a dependency.
/// </summary>
/// <remarks>
/// Every test lives in one transaction that is rolled back: the changes are global rows, and <c>aud.*</c> rows cannot be deleted. The
/// moment is later than any row of the other tests of the shared database.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-nightly-dependent-docs")]
public sealed partial class NightlyDependentDocumentsTests(SqlServerFixture sql)
{
    /// <summary>The document reads one registry through its methodology; another registry changes in every way the journal knows.</summary>
    [Theory]
    [InlineData("data")]
    [InlineData("definition")]
    [InlineData("entry")]
    [InlineData("external key")]
    [InlineData("csv import")]
    public async Task Change_of_a_registry_the_document_does_not_read_wakes_nobody(string change)
    {
        await using var w = await WorldAsync();
        await w.UseAsync(await w.BoundAsync(), await w.RegistryAsync("OWN"), "F1");

        await w.ChangeAsync(await w.RegistryAsync("OTHER"), change);

        Assert.Null(await w.ReasonAsync());
    }

    /// <summary>The same ways of changing, of the registry the document reads.</summary>
    [Theory]
    [InlineData("data", NightlyReason.Registry)]
    [InlineData("definition", NightlyReason.Configuration)]
    [InlineData("entry", NightlyReason.Configuration)]
    [InlineData("external key", NightlyReason.Configuration)]
    [InlineData("csv import", NightlyReason.Configuration)]
    public async Task Change_of_a_registry_the_document_reads_wakes_it(string change, NightlyReason expected)
    {
        await using var w = await WorldAsync();
        var registry = await w.RegistryAsync("OWN");
        await w.UseAsync(await w.BoundAsync(), registry, "F1");

        await w.ChangeAsync(registry, change);

        Assert.Equal(expected, await w.ReasonAsync());
    }

    /// <summary>Every way a document depends on a registry.</summary>
    [Theory]
    [InlineData("named")]
    [InlineData("gas composition")]
    [InlineData(RegistryReadReasons.LookupColumn)]
    [InlineData(RegistryReadReasons.ThroughRegistry)]
    [InlineData(RegistryReadReasons.ColumnDefault)]
    [InlineData(RegistryReadReasons.PossibleLookupColumn)]
    [InlineData(RegistryReadReasons.NamedEarlier)]
    [InlineData("library")]
    [InlineData("library of a library")]
    [InlineData("template formula")]
    [InlineData("substance list")]
    [InlineData("row filter")]
    [InlineData("lookup column bound later")]
    [InlineData("path from a lookup column bound later")]
    [InlineData("results of an earlier binding")]
    [InlineData("source document")]
    public async Task Every_way_of_depending_on_a_registry_wakes_the_document(string way)
    {
        await using var w = await WorldAsync();
        var registry = await w.RegistryAsync(way == "gas composition" ? "GAS" : "OWN");
        await w.DependAsync(way, registry);

        await w.ChangeAsync(registry, "data");

        Assert.Equal(NightlyReason.Registry, await w.ReasonAsync());
    }
}
