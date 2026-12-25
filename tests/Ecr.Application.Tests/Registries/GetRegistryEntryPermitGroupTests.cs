// tests/Ecr.Application.Tests/Registries/GetRegistryEntryPermitGroupTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// Permits PRMG: «unlisted» - запис, що сидить у комірці колонки-групи, читається за кодом ГРУПИ
/// (<c>GET /registries/PRMG_X/entries/{id}</c>), хоча належить реєстру-члену. Чужий реєстр, реєстр поза складом і реєстр
/// члена під Deny - та сама відповідь «запису немає», що й для неіснуючого (клас S18).
/// </summary>
/// <remarks>
/// Мутація: у <c>GetRegistryEntryHandler</c> повернути <c>entry.RegistryDefId != definition.Id</c> без
/// <c>LookupTargetMatcher</c> - тест «запис типу-члена через групу» червоний.
/// </remarks>
public sealed class GetRegistryEntryPermitGroupTests
{
    private const int GroupId = 900;
    private const int MemberId = 10;
    private const int OutsideId = 11;
    private const long MemberEntry = 2001;
    private const long OutsideEntry = 3001;

    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly FakePermitGroupResolver _groups = new FakePermitGroupResolver().WithGroup(GroupId, [MemberId]);

    public GetRegistryEntryPermitGroupTests()
    {
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(Profile());

        var group = Definition(GroupId, "PRMG_WATER");
        var member = Definition(MemberId, "PRM_WATER_A");
        var field = new RegistryFieldDef(MemberId, EcrCode.Create("LIMIT"), Names("LIMIT"), CellDataType.Decimal, 1);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(field, 501);
        member.AddField(field);
        var outside = Definition(OutsideId, "PRM_AIR");

        foreach (var definition in new[] { group, member, outside })
        {
            _registries.FindDefinitionAsync(definition.Code, Arg.Any<CancellationToken>()).Returns(definition);
            _registries.FindDefinitionByIdAsync(definition.Id, Arg.Any<CancellationToken>()).Returns(definition);
        }

        _registries.FindEntryAsync(MemberEntry, Arg.Any<CancellationToken>()).Returns(Entry(MemberEntry, MemberId, "N100"));
        _registries.FindEntryAsync(OutsideEntry, Arg.Any<CancellationToken>()).Returns(Entry(OutsideEntry, OutsideId, "A1"));

        var limit = new RegistryValue(MemberEntry, 501);
        limit.Set(CellDataType.Decimal, 12.5m, null);
        _registries.ListValuesAsync(MemberEntry, Arg.Any<CancellationToken>()).Returns([limit]);
        _registries.ListValuesAsync(OutsideEntry, Arg.Any<CancellationToken>()).Returns([]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Запис_типу_члена_читається_через_код_групи_з_полями_власного_реєстру()
    {
        var read = await Handler().HandleAsync("PRMG_WATER", MemberEntry, CancellationToken.None);

        Assert.Equal(MemberEntry, read.Id);
        Assert.Equal("N100", read.Code);
        Assert.Equal("12.5", read.Values["LIMIT"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Запис_типу_поза_складом_через_групу_не_читається()
    {
        var error = await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync("PRMG_WATER", OutsideEntry, CancellationToken.None));

        Assert.Equal("err.ECR-REG-0404.registryEntry", error.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Реєстр_члена_під_Deny_через_групу_відповідає_як_неіснуючий_запис()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(Profile(denied: $"Registry:{MemberId}"));

        var error = await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync("PRMG_WATER", MemberEntry, CancellationToken.None));

        Assert.Equal("err.ECR-REG-0404.registryEntry", error.Details!["messageKey"]);

        // Повна відповідь Deny-члена нерозрізнювана з неіснуючим записом (код, текст з точністю до Id, серіалізований Details).
        var missing = await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync("PRMG_WATER", MemberEntry + 12345, CancellationToken.None));
        Assert.Equal(missing.ErrorCode, error.ErrorCode);
        Assert.Equal(
            missing.Message.Replace((MemberEntry + 12345).ToString(System.Globalization.CultureInfo.InvariantCulture), "#", StringComparison.Ordinal),
            error.Message.Replace(MemberEntry.ToString(System.Globalization.CultureInfo.InvariantCulture), "#", StringComparison.Ordinal));
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(missing.Details!.Where(d => d.Key != "entryId").OrderBy(d => d.Key, StringComparer.Ordinal)),
            System.Text.Json.JsonSerializer.Serialize(error.Details!.Where(d => d.Key != "entryId").OrderBy(d => d.Key, StringComparer.Ordinal)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Без_резолвера_груп_запис_реєстру_члена_через_код_групи_не_читається()
    {
        var bare = new GetRegistryEntryHandler(_registries, _access, _user);

        await Assert.ThrowsAsync<NotFoundException>(
            () => bare.HandleAsync("PRMG_WATER", MemberEntry, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Звичайний_довідник_не_кличе_резолвер_груп()
    {
        _groups.ThrowOnUse = true;

        var read = await Handler().HandleAsync("PRM_WATER_A", MemberEntry, CancellationToken.None);

        Assert.Equal(MemberEntry, read.Id);
        Assert.Equal(0, _groups.Calls);
        Assert.Equal(0, _groups.EnsureFreshCalls);
    }

    /// <summary>Several names in one read: what is not in the group, is denied, deleted or not there is left out, all alike.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [InlineData(null, new[] { MemberEntry })]
    [InlineData("Registry:10", new long[0])]
    public async Task Names_of_a_group_are_only_those_this_reader_may_see(string? denied, long[] expected)
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(Profile(denied));
        var deleted = Entry(MemberEntry + 1, MemberId, "N101");
        deleted.SoftDelete();
        _registries.FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns([Entry(MemberEntry, MemberId, "N100"), Entry(OutsideEntry, OutsideId, "A1"), deleted]);

        var names = await Handler().NamesAsync("PRMG_WATER", [MemberEntry, OutsideEntry, MemberEntry + 1, 9999], null, CancellationToken.None);

        Assert.Equal(expected, names.Select(n => n.Id));
        await _registries.Received(1).FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
        await _registries.DidNotReceive().FindEntryAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    /// <summary>More entries than one request may ask for: refused with the limit and the count, nothing is read.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Too_many_names_in_one_request_are_refused_with_the_limit()
    {
        var ids = Enumerable.Range(1, GetRegistryEntryHandler.MaxNames + 1).Select(i => (long)i).ToList();

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().NamesAsync("PRM_WATER_A", ids, null, CancellationToken.None));

        Assert.Equal("200", error.Details!["max"]);
        Assert.Equal("201", error.Details["count"]);
        await _registries.DidNotReceive().FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    private GetRegistryEntryHandler Handler() => new(_registries, _access, _user, _groups);

    private static AccessProfile Profile(string? denied = null) => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p",
        UserId = 9,
        SecurityStamp = "s",
        Permissions = new HashSet<string>(["Registry.View"], StringComparer.Ordinal),
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = denied is null ? new HashSet<string>() : new HashSet<string> { denied },
        RoleIds = new HashSet<int>(),
    };

    private static RegistryDef Definition(int id, string code)
    {
        var definition = new RegistryDef(EcrCode.Create(code), Names(code), isTemporal: true);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(definition, id);
        return definition;
    }

    private static RegistryEntry Entry(long id, int registryDefId, string code)
    {
        var entry = new RegistryEntry(registryDefId, EcrCode.Create(code), Names(code));
        typeof(Entity<long>).GetProperty(nameof(Entity<long>.Id))!.SetValue(entry, id);
        return entry;
    }

    private static LocalizedText Names(string text) => new(new Dictionary<string, string> { ["en"] = text });
}
