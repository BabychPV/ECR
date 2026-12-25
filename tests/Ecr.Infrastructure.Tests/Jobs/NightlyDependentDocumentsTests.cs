using Ecr.Application.Calculations.RegistryReads;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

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
public sealed partial class NightlyDependentDocumentsTests(SqlServerFixture sql, ITestOutputHelper output)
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
    [InlineData("owner of a named registry added later")]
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

    /// <summary>Not known means dependent: the uses were not worked out, a version failed, or the record names no registry.</summary>
    [Theory]
    [InlineData("no state")]
    [InlineData("damaged state")]
    [InlineData("older rule")]
    [InlineData("not finished")]
    [InlineData("failed template")]
    [InlineData("failed methodology")]
    [InlineData("failed library")]
    [InlineData("given up template")]
    [InlineData("given up methodology")]
    [InlineData("given up library")]
    [InlineData("draft template")]
    [InlineData("unknown entry")]
    public async Task What_is_not_known_wakes_the_document(string unknown)
    {
        await using var w = await WorldAsync();
        var version = await w.BoundAsync();
        await w.MakeUnknownAsync(unknown, version);

        await w.ChangeAsync(await w.RegistryAsync("OTHER"), unknown == "unknown entry" ? "purged entry" : "data");

        Assert.NotNull(await w.ReasonAsync());
    }

    /// <summary>A failed version of another document says nothing about this one.</summary>
    [Fact]
    public async Task Failed_version_the_document_does_not_use_wakes_nobody()
    {
        await using var w = await WorldAsync();
        await w.BoundAsync();
        await w.StateAsync(templates: [int.MaxValue], methodologies: [int.MaxValue], libraries: [int.MaxValue]);

        await w.ChangeAsync(await w.RegistryAsync("OTHER"), "data");

        Assert.Null(await w.ReasonAsync());
    }

    /// <summary>
    /// A rule only checks an entry when it is saved and gives no value to a calculation: a registry that only a rule of the document's
    /// registry reads changes no number. The registry with the rule itself still counts.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Registry_read_only_by_a_rule_of_a_registry_wakes_nobody(bool changeTheReadOne, bool wakes)
    {
        await using var w = await WorldAsync();
        var registry = await w.RegistryAsync("OWN");
        var read = await w.RegistryAsync("RULED");
        await w.UseAsync(await w.BoundAsync(), registry, "F1");
        await w.RuleAsync(registry, read);

        await w.ChangeAsync(changeTheReadOne ? read : registry, "data");

        Assert.Equal(wakes, await w.ReasonAsync() is not null);
    }

    /// <summary>A published methodology wakes the documents it calculates, directly or as a library; also those it calculated before.</summary>
    [Theory]
    [InlineData("bound", true)]
    [InlineData("library", true)]
    [InlineData("results of an earlier binding", true)]
    [InlineData("unknown version", true)]
    [InlineData("another", false)]
    public async Task Publication_of_a_methodology_wakes_only_its_documents(string which, bool wakes)
    {
        await using var w = await WorldAsync();
        var bound = await w.BoundAsync();
        var published = which switch
        {
            "bound" => bound,
            "library" => await w.LibraryOfAsync(bound),
            "results of an earlier binding" => await w.CalculatedByAsync(),
            "unknown version" => int.MaxValue,
            _ => await w.MethodologyAsync("X"),
        };

        await w.PublicationAsync("calc.MethodologyVersion", published);

        Assert.Equal(wakes ? NightlyReason.Publication : (NightlyReason?)null, await w.ReasonAsync());
    }

    /// <summary>
    /// A night that skips the document forgets nothing: the next one asks about the same change again, so a use recorded in between (the job
    /// after a change of a binding) still wakes it.
    /// </summary>
    [Fact]
    public async Task Change_skipped_in_one_night_wakes_the_document_when_its_use_is_recorded_later()
    {
        await using var w = await WorldAsync();
        var version = await w.BoundAsync();
        var registry = await w.RegistryAsync("LATER");
        await w.ChangeAsync(registry, "data");
        Assert.Null(await w.ReasonAsync());

        await w.UseAsync(version, registry, "F1");

        Assert.Equal(NightlyReason.Registry, await w.ReasonAsync(published: true));
    }

    /// <summary>The year button does not say which documents this one reads, so there any changed registry still counts.</summary>
    [Fact]
    public async Task Year_button_still_counts_any_registry()
    {
        await using var w = await WorldAsync();
        await w.UseAsync(await w.BoundAsync(), await w.RegistryAsync("OWN"), "F1");

        await w.ChangeAsync(await w.RegistryAsync("OTHER"), "data");

        Assert.Equal(NightlyReason.Registry, await w.ReasonAsync(cellBranch: false));
    }

    /// <summary>The other global changes wake every document as before, also when an unrelated registry changed with them.</summary>
    [Theory]
    [InlineData("template", NightlyReason.Publication)]
    [InlineData("binding", NightlyReason.Configuration)]
    [InlineData("row filter", NightlyReason.Configuration)]
    [InlineData("package", NightlyReason.Configuration)]
    [InlineData("own cells", NightlyReason.Document)]
    public async Task Other_changes_are_still_found_behind_an_unrelated_registry(string other, NightlyReason expected)
    {
        await using var w = await WorldAsync();
        await w.ChangeAsync(await w.RegistryAsync("OTHER"), "data");
        await w.OtherChangeAsync(other);

        Assert.Equal(expected, await w.ReasonAsync());
    }
}
