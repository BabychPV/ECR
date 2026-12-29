using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>J01: units and registries in the preview of a move have names, each catalogue is read once.</summary>
/// <remarks>
/// Mutations: look a unit up only by its id - the declared relabel is red; leave out <c>FindDefinitionByIdAsync</c> - the switched off
/// registry is red; leave out <c>isHidden</c> - the hidden one is red; leave out the members of a group - the group with a hidden one is red; leave out
/// <c>EnsureFreshAsync</c> - the group changed on another node is red; take the first name instead of the reader's language - ru is red.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed class VersionMigrationItemNamesTests
{
    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();

    public VersionMigrationItemNamesTests()
    {
        var units = new[]
        {
            new UnitRef(11, "pct_vol", 7, SymbolL10n: new Dictionary<string, string> { ["en"] = "pct_vol" }),
            new UnitRef(12, "t", 1, SymbolL10n: new Dictionary<string, string> { ["en"] = "t", ["ru"] = "т" }),
        };
        _units.GetAsync(Arg.Any<CancellationToken>())
            .Returns(new UnitCatalogSnapshot(units.ToDictionary(u => u.Code, StringComparer.OrdinalIgnoreCase), new Dictionary<string, int>()));

        IReadOnlyList<RegistryDef> active = [Registry(5, "PLACES", ("en", "Places"), ("ru", "Места")), Registry(6, "NAMELESS")];
        _registries.ListDefinitionsAsync(Arg.Any<CancellationToken>()).Returns(active);
        var switchedOff = Registry(7, "OLD_PLACES", ("en", "Old places"));
        _registries.FindDefinitionByIdAsync(7, Arg.Any<CancellationToken>()).Returns(switchedOff);
    }

    [Theory]
    [InlineData("en", "UnitId", "11", "12", "% vol", "t")]
    [InlineData("ru", "UnitId", "11", "12", "% vol", "т")]
    [InlineData("ru", "UnitId", "pct_vol", "t", "% vol", "т")]
    [InlineData("en", "UnitId", null, "11", null, "% vol")]
    [InlineData("ru", "LookupRegistryDefId", "7", "5", "Old places", "Места")]
    [InlineData("en", "LookupRegistryDefId", "6", "404", "NAMELESS", "404")]
    [InlineData("en", "Ordinal", "11", "5", "11", "5")]
    public async Task A_value_is_said_as_a_person_knows_it(string language, string field, string? old, string? next, string? shownOld, string? shownNew)
    {
        var item = Assert.Single(await NamedAsync(language, Item(field, old, next)));

        Assert.Equal((shownOld, shownNew), (item.OldValue, item.NewValue));
    }

    [Fact]
    public async Task Each_catalogue_is_read_once_and_only_when_an_item_needs_it()
    {
        var other = Item("Ordinal", "1", "2");
        Assert.Same(other, Assert.Single(await NamedAsync("en", other)));
        await _units.DidNotReceive().GetAsync(Arg.Any<CancellationToken>());
        await _registries.DidNotReceive().ListDefinitionsAsync(Arg.Any<CancellationToken>());

        await NamedAsync("en", [.. Enumerable.Range(0, 20).SelectMany(_ => new[] { Item("UnitId", "11", "12"), Item("LookupRegistryDefId", "7", "5") })]);
        await _units.Received(1).GetAsync(Arg.Any<CancellationToken>());
        await _registries.Received(1).ListDefinitionsAsync(Arg.Any<CancellationToken>());
        await _registries.Received(1).FindDefinitionByIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A registry the reader may not see has neither a name nor an id here, whether it is in use, switched off or gone.</summary>
    [Theory]
    [InlineData("5")]
    [InlineData("7")]
    [InlineData("404")]
    public async Task A_hidden_registry_is_not_told(string id)
    {
        var item = Assert.Single(await VersionMigrationItemNames.ResolveAsync(
            [Item("LookupRegistryDefId", id, "6")], _units, _registries, i => i != 6, "en", CancellationToken.None));

        Assert.Equal(("{noAccess}", "NAMELESS"), (item.OldValue, item.NewValue));
        await _registries.DidNotReceive().FindDefinitionByIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The map of a header field: the ids of the entries of a registry the reader may not see are left out, the numbers stay.</summary>
    [Theory]
    [InlineData(0, 2, false, 1, null)]
    [InlineData(5, 0, true, 1, null)]
    [InlineData(6, 2, false, 0, 1)]
    [InlineData(52, 0, true, 1, null)]
    [InlineData(62, 2, false, 0, 1)]
    [InlineData(99, 2, false, 1, null)]
    public async Task The_entries_of_a_hidden_registry_are_only_counted(int hidden, int unmapped, bool truncated, int notUsable, int? notUsableTotal)
    {
        // Both fields point to a group of two registries.
        var groups = new FakePermitGroupResolver().WithGroup(5, [51, 52]).WithGroup(6, [61, 62]);

        var seen = Assert.Single(await VersionMigrationItemNames.LookupReportForAsync(
            [MapWithEntries()], VersionWithPlace(1, 5), VersionWithPlace(2, 6), groups, id => id == hidden, CancellationToken.None));

        Assert.Equal((unmapped, truncated, notUsable, notUsableTotal), (
            seen.UnmappedEntryIds.Count, seen.UnmappedTruncated, seen.TargetNotUsable.Count, seen.TargetNotUsablePart?.Total));
        Assert.Equal((3L, 7L, 1, 2), (seen.MappedValues, seen.UnmappedValues, seen.MappedEntries, seen.UnmappedEntries));
    }

    /// <summary>A hidden registry joined the group on another node: the members are asked for afresh before the ids are told, and only when there are some.</summary>
    [Fact]
    public async Task A_group_changed_on_another_node_hides_the_entries_at_once()
    {
        var groups = new FakePermitGroupResolver().WithGroup(5, [51]);
        groups.OnEnsureFresh = () => groups.WithGroup(5, [51, 52]);
        var item = MapWithEntries();

        await ForAsync(item with { UnmappedEntryIds = [], TargetNotUsable = [] });
        Assert.Equal(0, groups.EnsureFreshCalls);

        Assert.Empty((await ForAsync(item)).UnmappedEntryIds);
        Assert.Equal(1, groups.EnsureFreshCalls);

        async Task<LookupRemapReportItem> ForAsync(LookupRemapReportItem one)
            => Assert.Single(await VersionMigrationItemNames.LookupReportForAsync(
                [one], VersionWithPlace(1, 5), VersionWithPlace(2, 6), groups, id => id == 52, CancellationToken.None));
    }

    private static LookupRemapReportItem MapWithEntries()
        => new(
            new VersionMigrationLookupTarget("header", "PLACE"), Applied: true, MappedValues: 3, UnmappedValues: 7, MappedEntries: 1, UnmappedEntries: 2,
            UnmappedEntryIds: [101, 102], UnmappedTruncated: false, TargetNotUsable: [new LookupRemapNotUsable(201, "inactive")]);

    private static TemplateVersionSnapshot VersionWithPlace(int id, int registry)
    {
        var field = new HeaderFieldDef(
            id, EcrCode.Create("PLACE"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Place" }), 0, CellDataType.Lookup);
        field.SetLookup(registry);
        return new TemplateBuilder { TemplateVersionId = id }.Build() with { HeaderFields = [field] };
    }

    private Task<IReadOnlyList<VersionMigrationItem>> NamedAsync(string language, params VersionMigrationItem[] items)
        => VersionMigrationItemNames.ResolveAsync(items, _units, _registries, _ => false, language, CancellationToken.None);

    private static VersionMigrationItem Item(string field, string? old, string? next)
        => new("S.T.C", "Modified", ChangeClass.Guarded, 1, field, old, next);

    private static RegistryDef Registry(int id, string code, params (string Language, string Name)[] names)
    {
        var registry = new RegistryDef(
            EcrCode.Create(code), new LocalizedText(names.ToDictionary(n => n.Language, n => n.Name)), isTemporal: false);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(registry, id);
        return registry;
    }
}
