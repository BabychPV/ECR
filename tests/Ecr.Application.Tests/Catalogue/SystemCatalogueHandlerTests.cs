using Ecr.Application.Catalogue;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Catalogue;

/// <summary>F400, portion 3: who sees what of the catalogue, its pages and its refusals.</summary>
[Trait("Finding", "F400")]
public sealed class SystemCatalogueHandlerTests
{
    private const int DeniedRegistry = 7;
    private readonly ISystemCatalogueStore _store = Substitute.For<ISystemCatalogueStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();

    [Fact]
    public async Task Each_kind_asks_for_the_right_of_the_thing_itself_and_the_rest_is_counted()
    {
        Has([Thing("template/T/S/A", CatalogueKinds.Table), Thing("registry/R", CatalogueKinds.Registry, 1), Thing("permit/P", CatalogueKinds.Permit, 2),
            Thing("permit/P/L", CatalogueKinds.PermitTable, 3, 2), Thing("gas/flow", CatalogueKinds.Gas, 4), Thing("pi/X", CatalogueKinds.Pi),
            Thing("result/M", CatalogueKinds.MethodologyResult)]);

        Assert.Equal(["pi/X", "result/M", "template/T/S/A"], await SeenByAsync("Calculation.View").ConfigureAwait(true));
        Assert.Equal(["pi/X", "template/T/S/A"], await SeenByAsync("ReportDataset.View").ConfigureAwait(true));
        Assert.Equal(
            ["permit/P", "permit/P/L", "pi/X", "registry/R", "template/T/S/A"],
            await SeenByAsync("ReportDataset.View", "Registry.View").ConfigureAwait(true));
        Assert.Equal(["gas/flow", "pi/X", "template/T/S/A"], await SeenByAsync("ReportDataset.View", "GasComposition.View").ConfigureAwait(true));
        Assert.Equal(4, (await Handler().FindAsync(null, null, new CursorRequest(), CancellationToken.None).ConfigureAwait(true)).NotShown);
        await Assert.ThrowsAsync<AccessDeniedException>(() => SeenByAsync("Registry.View")).ConfigureAwait(true);
    }

    [Fact]
    public async Task A_denied_registry_hides_what_stands_on_it_and_every_link_to_it()
    {
        var table = Thing("permit/P/L", CatalogueKinds.PermitTable, 8, DeniedRegistry);
        var seen = Thing("registry/R", CatalogueKinds.Registry, 1);
        Has([Thing("permit/P", CatalogueKinds.Permit, DeniedRegistry), table, seen]);
        _store.DetailsAsync(Arg.Any<IReadOnlyCollection<CatalogueEntry>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, CatalogueDetail>
        {
            ["registry/R"] = new(
                [new CatalogueFieldDto("PERMIT", new CatalogueNames("Permit", "Permit", "Permit"), "Lookup", null, false, null, "permit/P", null, null, null)],
                [new CatalogueLinkDto("permit/P", false, "PERMIT")]),
        });
        Person(new AccessBuilder().Permission("Calculation.View").Permission("Registry.View").Deny(ResourceKind.Registry, DeniedRegistry));

        var page = await Handler().FindAsync("P", null, new CursorRequest(), CancellationToken.None).ConfigureAwait(true);
        var described = await Handler().DescribeAsync(["permit/P/L", "registry/R", "registry/NONE"], CancellationToken.None).ConfigureAwait(true);

        Assert.Empty(page.Items);
        Assert.Equal(2, page.NotShown);
        Assert.Equal([false, true, false], described.Select(d => d.Found));
        Assert.Equal(described[2] with { Address = "permit/P/L" }, described[0] with { Fields = described[2].Fields, Links = described[2].Links });
        Assert.Null(Assert.Single(described[1].Fields).LinksTo);
        Assert.Empty(described[1].Links);
    }

    /// <summary>As in the list of registries: a grant for one registry opens that registry, not a list.</summary>
    [Fact]
    public async Task A_grant_for_one_registry_gives_no_list_and_no_description()
    {
        Has([Thing("registry/R", CatalogueKinds.Registry, 1), Thing("registry/S", CatalogueKinds.Registry, 2)]);
        Person(new AccessBuilder().Permission("Calculation.View").Grant(ResourceKind.Registry, 1, GrantLevel.Read));

        var page = await Handler().FindAsync(null, null, new CursorRequest(), CancellationToken.None).ConfigureAwait(true);

        Assert.Equal((0, 2), (page.Total, page.NotShown));
        Assert.False(Assert.Single(await Handler().DescribeAsync(["registry/R"], CancellationToken.None).ConfigureAwait(true)).Found);
    }

    /// <summary>The count is of the kind, not of the search: otherwise a search would tell that a hidden name exists.</summary>
    [Fact]
    public async Task The_count_of_what_is_not_shown_does_not_depend_on_the_text()
    {
        Has([Thing("registry/SECRET", CatalogueKinds.Registry, 1), Thing("pi/X", CatalogueKinds.Pi)]);
        Person(new AccessBuilder().Permission("Calculation.View"));

        var hit = await Handler().FindAsync("SECRET", null, new CursorRequest(), CancellationToken.None).ConfigureAwait(true);
        var miss = await Handler().FindAsync("OTHER", null, new CursorRequest(), CancellationToken.None).ConfigureAwait(true);

        Assert.Equal((1, 0), (hit.NotShown, hit.Total));
        Assert.Equal((1, 0), (miss.NotShown, miss.Total));
    }

    [Fact]
    public async Task The_list_ends_at_fifty_and_the_cursor_gives_the_rest_once()
    {
        Has([.. Enumerable.Range(0, 120).Select(i => Thing($"pi/X{i:D3}", CatalogueKinds.Pi))]);
        Person(new AccessBuilder().Permission("Calculation.View"));
        var addresses = new List<string>();
        var sizes = new List<int>();
        string? cursor = null;
        do
        {
            var page = await Handler().FindAsync(null, CatalogueKinds.Pi, new CursorRequest(Cursor: cursor), CancellationToken.None).ConfigureAwait(true);
            Assert.Equal(120, page.Total);
            sizes.Add(page.Items.Count);
            addresses.AddRange(page.Items.Select(i => i.Address));
            cursor = page.NextCursor;
        }
        while (cursor is not null && sizes.Count < 5);

        Assert.Equal([50, 50, 20], sizes);
        Assert.Equal(120, addresses.Distinct().Count());
        Assert.Equal(3, (await Handler().FindAsync(null, null, new CursorRequest(3), CancellationToken.None).ConfigureAwait(true)).Items.Count);
        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().FindAsync(null, null, new CursorRequest(CursorRequest.MaxLimit + 1), CancellationToken.None)).ConfigureAwait(true);
        Assert.Equal("err.ECR-REQ-0422.pageSizeOutOfRange", refusal.Details!["messageKey"]);
        refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().FindAsync(new string('x', SystemCatalogueHandler.MaxText + 1), null, new CursorRequest(), CancellationToken.None)).ConfigureAwait(true);
        Assert.Equal("err.ECR-REQ-0422.catalogueTextTooLong", refusal.Details!["messageKey"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task More_than_fifty_addresses_or_none_are_refused_with_the_limit(int count)
    {
        Has([]);
        Person(new AccessBuilder().Permission("Calculation.View"));

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().DescribeAsync([.. Enumerable.Range(0, count).Select(i => $"pi/{i}")], CancellationToken.None)).ConfigureAwait(true);

        Assert.Equal("err.ECR-REQ-0422.catalogueAddressCount", refusal.Details!["messageKey"]);
        Assert.Equal("50", refusal.Details["limit"]);
    }

    [Fact]
    public async Task An_unknown_kind_is_refused_with_the_kinds_there_are()
    {
        Has([]);
        Person(new AccessBuilder().Permission("Calculation.View"));

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().FindAsync(null, "cell", new CursorRequest(), CancellationToken.None)).ConfigureAwait(true);

        Assert.Equal("err.ECR-REQ-0422.catalogueKindUnknown", refusal.Details!["messageKey"]);
        Assert.Contains("permitTable", (string)refusal.Details["kinds"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_name_is_the_English_one_then_any_then_the_code()
    {
        static LocalizedText Text(params (string Language, string Name)[] names) => new(names.ToDictionary(n => n.Language, n => n.Name));

        Assert.Equal(new CatalogueNames("Water", "Water", "Су"), CatalogueNames.Of(Text(("en", "Water"), ("ru", " "), ("kz", "Су")), "W"));
        Assert.Equal(new CatalogueNames("Вода", "Вода", "Вода"), CatalogueNames.Of(Text(("ru", "Вода")), "W"));
        Assert.Equal(new CatalogueNames("W", "W", "W"), CatalogueNames.Of(Text(), "W"));
        Assert.Equal(new CatalogueNames("W", "W", "W"), CatalogueNames.Of(null, "W"));
    }

    private static CatalogueEntry Thing(string address, string kind, params int[] registries)
    {
        var code = address[(address.LastIndexOf('/') + 1)..];
        return new CatalogueEntry(
            new CatalogueItemDto(address, kind, code, new CatalogueNames(code, code, code), null, CatalogueGrains.Entry, CatalogueTimes.None, null,
                new CatalogueUseDto(CatalogueUses.NotYet, null, CatalogueUseReasons.NoReader), new CatalogueUseDto(CatalogueUses.NotYet, null, CatalogueUseReasons.NoReader)),
            registries.FirstOrDefault(), registries);
    }

    private void Has(IReadOnlyList<CatalogueEntry> things)
    {
        _store.IndexAsync(Arg.Any<CancellationToken>()).Returns(new CatalogueIndex(
            things.ToDictionary(t => t.Item.Address, StringComparer.OrdinalIgnoreCase), false));
        _store.DetailsAsync(Arg.Any<IReadOnlyCollection<CatalogueEntry>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, CatalogueDetail>());
    }

    private void Person(AccessBuilder rights)
    {
        _user.UserId.Returns(rights.UserId);
        _access.BuildProfileAsync(rights.UserId, Arg.Any<CancellationToken>()).Returns(rights.Build());
    }

    private async Task<List<string>> SeenByAsync(params string[] permissions)
    {
        var rights = new AccessBuilder();
        foreach (var permission in permissions)
        {
            rights.Permission(permission);
        }

        Person(rights);
        return [.. (await Handler().FindAsync(null, null, new CursorRequest(), CancellationToken.None).ConfigureAwait(false)).Items.Select(i => i.Address)];
    }

    private SystemCatalogueHandler Handler() => new(_store, _access, _user);
}
