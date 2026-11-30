// tests/Ecr.Application.Tests/Registries/RegistryResolverTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Application.Registries.Dto;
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
/// Темпоральний резолвінг «станом на дату **періоду**», а не «на сьогодні» —
/// різниця стає видимою, коли звіт за минулий рік перераховують цього року.
/// </summary>
public sealed class RegistryResolverTests
{
    /// <summary>Довідник дозволів.</summary>
    private const int Permits = 4;

    /// <summary>Довідник водних об'єктів — той, що звужується каскадом.</summary>
    private const int WaterBodies = 5;

    /// <summary>Дата періоду, за який заповнюють документ: березень 2026.</summary>
    private static readonly DateOnly MarchPeriod = new(2026, 3, 31);

    /// <summary>«Сьогодні» — на пів року пізніше за період.</summary>
    private static readonly DateTime Now = new(2026, 10, 15, 8, 0, 0, DateTimeKind.Utc);

    private readonly RegistryResolver _resolver = new();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();

    public RegistryResolverTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _user.Language.Returns("en");
        _user.CorrelationId.Returns("test");

        // Права перевіряються в обробнику, а не атрибутом контролера
        // (архітектурне правило 7). Тут вони видані: предмет цих тестів —
        // правила довідників, а не доступ.
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(Profile());
    }

    /// <summary>Профіль із правами на довідники.</summary>
    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p",
        UserId = 9,
        SecurityStamp = "s",
        Permissions = new HashSet<string>(StringComparer.Ordinal)
        {
            "Registry.View", "Registry.EditData", "Registry.EditDefinition",
        },
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(),
        RoleIds = new HashSet<int>(),
    };

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-8.1")]
    public void Дозвіл_чинний_на_дату_періоду_потрапляє_у_список()
    {
        var permit = Entry(101, Permits, "PERMIT_A", from: new DateOnly(2025, 1, 1), to: new DateOnly(2027, 1, 1));

        var resolved = _resolver.Resolve([permit], [], MarchPeriod, parentEntryId: null);

        Assert.Equal([101L], resolved);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Дозвіл_що_втратив_чинність_до_періоду_не_потрапляє()
    {
        // Дозвіл, чинний по 30 березня включно, — у напівінтервалі це
        // `[…, 31 березня)` (крок `I.10`).
        var expired = Entry(102, Permits, "PERMIT_OLD", from: new DateOnly(2020, 1, 1), to: new DateOnly(2026, 3, 31));
        var current = Entry(101, Permits, "PERMIT_A", from: new DateOnly(2025, 1, 1), to: null);

        var resolved = _resolver.Resolve([expired, current], [], MarchPeriod, parentEntryId: null);

        // ⚠ Верхня межа ВИКЛЮЧНА: у звіті за 31 березня дозвіл уже нечинний,
        // у звіті за 30-те — ще чинний. Помилка на день тут не видима нікому,
        // крім того, хто звіряє з паперовим дозволом.
        Assert.Equal([101L], resolved);
        Assert.Contains(102L, _resolver.Resolve([expired], [], new DateOnly(2026, 3, 30), null));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Дозвіл_що_набуде_чинності_пізніше_не_потрапляє()
    {
        var future = Entry(103, Permits, "PERMIT_NEW", from: new DateOnly(2026, 4, 1), to: null);

        Assert.Empty(_resolver.Resolve([future], [], MarchPeriod, parentEntryId: null));

        // І з першого ж дня чинності — з'являється. Виключний початок зробив би
        // дозвіл недоступним у день, яким його видали.
        Assert.Equal([103L], _resolver.Resolve([future], [], new DateOnly(2026, 4, 1), null));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Резолвінг_робиться_на_дату_періоду_а_не_на_поточну_дату()
    {
        // Дозвіл, чинний у березні і закритий у червні. Сьогодні — жовтень.
        var permit = Entry(101, Permits, "PERMIT_A", from: new DateOnly(2025, 1, 1), to: new DateOnly(2026, 7, 1));

        var forPeriod = _resolver.Resolve([permit], [], MarchPeriod, parentEntryId: null);
        var forToday = _resolver.Resolve([permit], [], DateOnly.FromDateTime(Now), parentEntryId: null);

        // ⛔ Ось уся суть темпоральності: перерахунок березневого звіту в жовтні
        // мусить бачити березневий перелік. Резолвінг «на сьогодні» тихо
        // прибрав би дозвіл, і документ, який рік був валідним, став би
        // осиротілим — не тому, що щось змінилося, а тому, що його відкрили.
        Assert.Equal([101L], forPeriod);
        Assert.Empty(forToday);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-8.4")]
    public void Каскад_звужує_список_водних_обєктів_за_обраним_дозволом()
    {
        var river = Entry(201, WaterBodies, "RIVER_1", ordinal: 1);
        var lake = Entry(202, WaterBodies, "LAKE_1", ordinal: 2);
        var sea = Entry(203, WaterBodies, "SEA_1", ordinal: 3);

        // Дозвіл 101 покриває річку і озеро; море належить іншому дозволу.
        RegistryEntryLink[] links =
        [
            new(101, 201, "permit-water-body"),
            new(101, 202, "permit-water-body"),
            new(999, 203, "permit-water-body"),
        ];

        var all = _resolver.Resolve([river, lake, sea], links, MarchPeriod, parentEntryId: null);
        var narrowed = _resolver.Resolve([river, lake, sea], links, MarchPeriod, parentEntryId: 101);

        // Порядок — за Ordinal, а не за кодом: алфавіт кодів для людини нічого
        // не означає, і список «стрибав» би щоразу, коли запис перейменують.
        Assert.Equal([201L, 202L, 203L], all);
        Assert.Equal([201L, 202L], narrowed);

        // ⚠ Дозвіл без жодного водного об'єкта дає ПОРОЖНІЙ список, а не
        // повний. Показати всі — означає мовчки скасувати каскад саме там, де
        // він потрібен: користувач обрав би об'єкт, не покритий дозволом.
        Assert.Empty(_resolver.Resolve([river, lake, sea], links, MarchPeriod, parentEntryId: 555));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-8.6")]
    public async Task Запис_на_який_посилаються_дані_не_видаляється_ECR_REG_0409()
    {
        var entry = Entry(101, Permits, "PERMIT_A");
        _registries.FindEntryAsync(101, Arg.Any<CancellationToken>()).Returns(entry);
        _registries.CountReferencesAsync(101, Arg.Any<CancellationToken>())
            .Returns(RegistryEntryReferences.None with { Cells = 17 });

        /*
         * ⚠ Довідник тепер читається ДО запису — за кодом зі шляху (`BE-01`, S18), і запис
         * має йому належати. Без цієї заглушки тест падав би на 404 — тобто на чужій причині,
         * і твердження про 409 лишалося б неперевіреним.
         */
        _registries.FindDefinitionAsync("PERMITS", Arg.Any<CancellationToken>()).Returns(Definition());

        var handler = new DeleteRegistryEntryHandler(_registries, _uow, _audit, _access, _user, _clock);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.HandleAsync("PERMITS", 101, CancellationToken.None));

        Assert.Equal("ECR-REG-0409", error.ErrorCode);

        // ⚠ Запис лишається недоторканим: не «видалений логічно», а саме не
        // змінений. У комірках лежить його Id (ФВ-8.8), і вимкнений запис
        // зробив би поданий два роки тому звіт нечитабельним.
        Assert.False(entry.IsDeleted);
        Assert.True(entry.IsActive);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());

        // ⚠ Заглушка ВИКОНУЄ замикання. Без неї «успішне видалення» нижче не
        // зберігало б нічого й не писало в журнал, а тест лишався б зеленим на
        // прапорці, який ставиться ще до транзакції.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        // Без посилань — видалення логічне і проходить.
        _registries.CountReferencesAsync(101, Arg.Any<CancellationToken>()).Returns(RegistryEntryReferences.None);
        await handler.HandleAsync("PERMITS", 101, CancellationToken.None);
        Assert.True(entry.IsDeleted);

        // ⛔ І лишає слід: видалення без запису в журналі не відрізнити від
        // запису, якого ніколи не заводили.
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(
                r => r.EntityType == "dic.RegistryEntry" && r.Operation == "Delete"),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Секвенційний пре-чек у <c>UpsertRegistryEntryHandler.CreateAsync</c> —
    /// ⛔ Q-30x: без <c>Details["messageKey"]</c> подробиця доїжджала клієнту
    /// сирим українським реченням незалежно від мови інтерфейсу.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-8.6")]
    public async Task Створення_запису_з_зайнятим_кодом_несе_ключ_каталогу()
    {
        var definition = Definition();
        var duplicate = Entry(101, Permits, "PERMIT_A");

        _registries.FindDefinitionByIdAsync(Permits, Arg.Any<CancellationToken>()).Returns(definition);
        _registries.FindEntryByCodeAsync(Permits, "PERMIT_A", Arg.Any<CancellationToken>()).Returns(duplicate);

        var handler = new UpsertRegistryEntryHandler(_registries, _access, _user, new RegistryEntryWriter(_registries, _uow, _audit, _user, _clock));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => handler.HandleAsync(
            new RegistryEntryUpsertDto(
                Id: null, RegistryDefId: Permits, Code: "PERMIT_A",
                Display: Text("Дозвіл A (дублікат)"),
                ParentEntryId: null,
                Values: new Dictionary<string, object?>()),
            CancellationToken.None));

        Assert.Equal("ECR-REG-0409", error.ErrorCode);
        Assert.NotNull(error.Details);
        Assert.Equal("err.ECR-REG-0409.entryCodeTaken", error.Details!["messageKey"]);
        Assert.Equal("PERMIT_A", error.Details["code"]);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Зміна_записів_інкрементує_ревізію_даних_реєстру()
    {
        var definition = Definition();
        var entry = Entry(101, Permits, "PERMIT_A");

        _registries.FindDefinitionByIdAsync(Permits, Arg.Any<CancellationToken>()).Returns(definition);
        _registries.FindEntryAsync(101, Arg.Any<CancellationToken>()).Returns(entry);

        var before = definition.DataRevision;

        // ⚠ Заглушка ВИКОНУЄ замикання: збереження запису йде транзакцією (D1-05 — блокування й
        // звірка версії опису), і без цього `SaveChangesAsync` усередині не викликався б узагалі.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        await new UpsertRegistryEntryHandler(_registries, _access, _user, new RegistryEntryWriter(_registries, _uow, _audit, _user, _clock)).HandleAsync(
            new RegistryEntryUpsertDto(
                Id: 101, RegistryDefId: Permits, Code: "PERMIT_A",
                Display: Text("Дозвіл A (перейменований)"),
                ParentEntryId: null,
                Values: new Dictionary<string, object?>()),
            CancellationToken.None);

        // ⚠ Ревізія рухається навіть від зміни самої лише назви: саме вона
        // лежить у ключі кешу списків. Без інкременту grid показував би старий
        // підпис до перезапуску процесу — і ніхто б не зрозумів, чому.
        Assert.Equal(before + 1, definition.DataRevision);
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>Опис довідника з призначеним <c>Id</c> — його дає база.</summary>
    private static RegistryDef Definition()
    {
        var definition = new RegistryDef(EcrCode.Create("PERMITS"), Text("Permits"), isTemporal: true);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(definition, Permits);
        return definition;
    }

    private static LocalizedText Text(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Запис довідника з призначеним <c>Id</c> — його дає база.</summary>
    private static RegistryEntry Entry(
        long id, int registryDefId, string code,
        DateOnly? from = null, DateOnly? to = null, int ordinal = 0)
    {
        var entry = new RegistryEntry(registryDefId, EcrCode.Create(code), Text(code));
        typeof(Entity<long>).GetProperty(nameof(Entity<long>.Id))!.SetValue(entry, id);
        entry.SetOrdinal(ordinal);

        if (from is not null || to is not null)
        {
            entry.SetValidity(from, to);
        }

        return entry;
    }
}
