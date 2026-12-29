using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Errors;
using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>D9: перелік сутностей збору відкритий і для Integration.View (лише читання), закритий без обох прав.</summary>
public sealed class ListSourceEntitiesPermissionTests
{
    private static ListSourceEntitiesHandler Handler(string? permission, ICollectionStore store)
        => Handler(permission is null ? [] : [permission], store);

    private static ListSourceEntitiesHandler Handler(string[] permissions, ICollectionStore store)
    {
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(7);
        var builder = new AccessBuilder { UserId = 7 };
        foreach (var permission in permissions)
        {
            builder.Permission(permission);
        }

        access.BuildProfileAsync(7, Arg.Any<CancellationToken>()).Returns(builder.Build());

        return new ListSourceEntitiesHandler(store, access, user);
    }

    [Theory]
    [InlineData("Integration.View")]
    [InlineData("Integration.Manage")]
    public async Task View_і_Manage_бачать_перелік(string permission)
    {
        var store = Substitute.For<ICollectionStore>();
        store.ListSourceEntitiesAsync(Arg.Any<CancellationToken>()).Returns([]);

        var rows = await Handler(permission, store).HandleAsync(CancellationToken.None);

        Assert.Empty(rows);
        await store.Received(1).ListSourceEntitiesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Стороннє_право_дає_відмову_і_до_сховища_не_доходить()
    {
        var store = Substitute.For<ICollectionStore>();

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler("Registry.EditData", store).HandleAsync(CancellationToken.None));

        await store.DidNotReceive().ListSourceEntitiesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Finding", "F294")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_name_of_what_an_entity_writes_to_needs_the_right_to_see_it(bool calculations, bool registries)
    {
        var store = Substitute.For<ICollectionStore>();
        store.ListSourceEntitiesAsync(Arg.Any<CancellationToken>()).Returns([Row(1), Row(2), Row(3)]);
        store.ListSourceEntityTargetsAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<int, SourceEntityTarget>
        {
            [1] = new(SourceEntityTargetKind.Calculation, 11, "FLARE", null, 21, "MTD"),
            [2] = new(SourceEntityTargetKind.Registry, 12, "STACKS", new LocalizedText(new Dictionary<string, string> { ["en"] = "Stacks" })),
        });
        string[] permissions =
        [
            "Integration.View", .. calculations ? ["Calculation.View"] : Array.Empty<string>(), .. registries ? ["Registry.View"] : Array.Empty<string>(),
        ];

        var rows = await Handler(permissions, store).HandleAsync(CancellationToken.None);

        var calculation = rows[0].Target!;
        Assert.Equal(SourceEntityTargetKind.Calculation, calculation.Kind);
        Assert.Equal(calculations ? 11 : null, calculation.Id);
        Assert.Equal(calculations ? "FLARE" : null, calculation.Code);
        Assert.Equal(calculations ? "MTD" : null, calculation.MethodologyCode);
        var registry = rows[1].Target!;
        Assert.Equal(SourceEntityTargetKind.Registry, registry.Kind);
        Assert.Equal(registries ? 12 : null, registry.Id);
        Assert.Equal(registries ? "STACKS" : null, registry.Code);
        Assert.Equal(registries, registry.NameL10n is not null);
        Assert.Null(rows[2].Target);
    }

    private static SourceEntityStatus Row(int id)
        => new(id, $"E{id}", null, null, "PiSqlClient", true, null, null, 7, "PI", RegistryMissingPolicy.MarkOrphaned, null, null, false);
}
