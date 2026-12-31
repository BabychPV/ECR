// tests/Ecr.Application.Tests/Registries/RegistryDefinitionTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Dto;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// Конструктор довідника (<c>ФВ-8.12</c>): поля, зв'язки, правила, мапінг,
/// історія.
/// </summary>
/// <remarks>
/// ⚠ Трейт <c>ФВ-8.12</c> стоїть на <b>клієнтських</b> тестах
/// (<c>constructor.test.tsx</c>), бо вимога дослівно каже «UI: конструктор
/// довідника». Тут перевіряється те, без чого той екран не має що показувати:
/// що чотири області доходять до нього однією відповіддю і що збереження не
/// приймає опису, який перетлумачує вже збережені записи.
/// </remarks>
public sealed class RegistryDefinitionTests
{
    private const int PermitsId = 4;
    private const int SubstancesId = 5;

    private static readonly DateTime Now = new(2026, 10, 15, 8, 0, 0, DateTimeKind.Utc);

    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly IAuditReader _auditReader = Substitute.For<IAuditReader>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();
    private readonly IRegistryKeyStore _keys = Substitute.For<IRegistryKeyStore>();

    private readonly RegistryDef _permits;
    private readonly RegistryDef _substances;
    private readonly List<RegistryRuleDef> _rules;

    public RegistryDefinitionTests()
    {
        // ⛔ Q-244: обробник тепер виконує аудит/SaveChanges через
        // IUnitOfWork.ExecuteInTransactionAsync(Func<CancellationToken, Task>, ...).
        // Без цього налаштування NSubstitute ніколи не викликає передане
        // замикання — жодна перевірка нижче не виконалась би насправді.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _user.CorrelationId.Returns("test");

        // HSE301 U1: одиниці поля звіряються з довідником. Кілограм і тонна —
        // ті, що бере тест зміни одиниці нижче; 777 навмисно немає.
        _units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
            {
                ["kg"] = new(1, "kg", 1),
                ["t"] = new(8, "t", 1, 1000m),
            },
            new Dictionary<string, int>(StringComparer.Ordinal)));

        // BE-24 крок 2: пряме збереження публікує одразу — тому і `Registry.Publish`.
        Allow("Registry.View", "Registry.EditDefinition", "Registry.Publish");

        _permits = Definition("PERMIT", PermitsId);
        _substances = Definition("SUBSTANCE", SubstancesId);

        // Поля: ключове, посилання на інший довідник (каскад), посилання на
        // себе (ієрархія) і поле, яке наповнює зовнішнє джерело.
        AddField(_permits, 41, "Number", CellDataType.String, ordinal: 1, isKey: true);
        AddField(_permits, 42, "Substance", CellDataType.Lookup, ordinal: 2, refRegistry: SubstancesId);
        AddField(_permits, 43, "Parent", CellDataType.Lookup, ordinal: 3, refRegistry: PermitsId);
        AddField(_permits, 44, "Limit", CellDataType.Decimal, ordinal: 4);

        // ⛔ Усі ЧОТИРИ види правил (директива №06 `H-10`), і саме чотири:
        // п'ятого — `ValidityWindow` — немає, бо вікно чинності це поля
        // запису, а не правило (`ФВ-8.5`).
        _rules =
        [
            Rule(101, "IndicatorRequired", RegistryRuleKind.RequiredWhen, "[Type] = 'Emission'"),
            Rule(102, "CodeUnique", RegistryRuleKind.UniqueWithin, "[Number]"),
            Rule(103, "LimitPositive", RegistryRuleKind.Expression, "[Limit] > 0"),
            Rule(104, "SubstanceExists", RegistryRuleKind.CrossRegistry, "[Substance] IN SUBSTANCE"),
        ];

        _registries.FindDefinitionAsync("PERMIT", Arg.Any<CancellationToken>()).Returns(_permits);
        _registries.ListDefinitionsAsync(Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RegistryDef>>([_permits, _substances]);
        _registries.ListRulesAsync(PermitsId, Arg.Any<CancellationToken>())
            .Returns(_ => (IReadOnlyList<RegistryRuleDef>)_rules.ToList());
        _registries.ListFieldMappingsAsync(PermitsId, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RegistryFieldMapping>>(
            [
                new RegistryFieldMapping(
                    FieldMapId: 7, RegistryFieldDefId: 44, SourceCode: "PI_PERMITS",
                    SourceField: "Permit_Limit", TransformCode: "Last",
                    SourceUnitCode: "m3", TargetUnitCode: "km3", IsActive: true),

                // ⚠ Мапінг на поле, якого в довіднику немає: він мусить
                // відсіятися, а не приїхати рядком «поле ?».
                new RegistryFieldMapping(
                    FieldMapId: 8, RegistryFieldDefId: 999, SourceCode: "PI_PERMITS",
                    SourceField: "Ghost", TransformCode: null,
                    SourceUnitCode: null, TargetUnitCode: null, IsActive: false),
            ]);
        _registries.ListLinkKindsAsync(PermitsId, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RegistryLinkKindStat>>(
                [new RegistryLinkKindStat("permit-water-body", 12)]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Опис_приходить_однією_відповіддю_з_усіма_чотирма_областями()
    {
        // ⛔ Саме це і є «конструктор довідника (поля, зв'язки, правила,
        // мапінг)»: чотири області разом. Чотири запити давали б чотири різні
        // моменти часу на одному екрані.
        var definition = await Definitions().HandleAsync("PERMIT", default);

        Assert.Equal(4, definition.Fields.Count);

        // Зв'язки ОБЧИСЛЮЮТЬСЯ: `cfg.RegistryRelationDef` у схемі немає.
        Assert.Contains(definition.Relations, r => r.Kind == "Cascade" && r.FieldCode == "Substance");
        Assert.Contains(definition.Relations, r => r.Kind == "Hierarchy" && r.FieldCode == "Parent");
        Assert.Contains(definition.Relations, r => r.Kind == "Association" && r.LinkCount == 12);

        // ⛔ Чотири види правил, і всі чотири доходять до екрана.
        Assert.Equal(
            ["CrossRegistry", "Expression", "RequiredWhen", "UniqueWithin"],
            definition.Rules.Select(r => r.RuleKind).Order(StringComparer.Ordinal).ToList());

        // Мапінг названий КОДОМ поля, а не його ідентифікатором: на екрані
        // конструктора число 44 не означає нічого.
        var mapping = Assert.Single(definition.Mappings);
        Assert.Equal("Limit", mapping.FieldCode);
        Assert.Equal("m3", mapping.SourceUnitCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Каскад_і_ієрархія_розрізняються_за_ціллю_а_не_за_назвою_поля()
    {
        // ⚠ Поле, що вказує на ВЛАСНИЙ довідник, — ієрархія; на чужий —
        // каскад. Помилка тут дала б у конструкторі дозволів «каскад на самого
        // себе», тобто фільтр, який виглядає працюючим і нічого не звужує.
        var definition = await Definitions().HandleAsync("PERMIT", default);

        var hierarchy = Assert.Single(definition.Relations, r => r.Kind == "Hierarchy");
        Assert.Equal(PermitsId, hierarchy.TargetRegistryDefId);
        Assert.Equal("PERMIT", hierarchy.TargetRegistryCode);

        var cascade = Assert.Single(definition.Relations, r => r.Kind == "Cascade");
        Assert.Equal("SUBSTANCE", cascade.TargetRegistryCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Без_права_Registry_View_опис_не_читається()
    {
        Allow("Registry.EditData");

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Definitions().HandleAsync("PERMIT", default));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Правка_опису_вимагає_EditDefinition_а_не_EditData()
    {
        // ⛔ Це різні люди. Той, хто заводить речовину, і той, хто вирішує, що
        // в довіднику речовин узагалі є поле «клас небезпеки», — не одна роль.
        Allow("Registry.EditData", "Registry.View");

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Saves().HandleAsync("PERMIT", Request(), default, "\"1\""));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Пʼятий_вид_правила_відхиляється()
    {
        // ⛔ Директива №06 `H-10`: видів рівно ЧОТИРИ. `ValidityWindow`
        // виглядає правдоподібно — він стоїть п'ятим у `reference/design/07`
        // — і саме тому мусить бути відхилений явно: вікно чинності це поля
        // запису (`ФВ-8.5`), і правило-дублер дало б два джерела істини.
        var request = Request(rules:
        [
            new RegistryRuleSaveDto(
                null, "PermitWindow", "ValidityWindow", "[ValidTo]", "Error", Text("вікно"), null, true),
        ]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", request, default, "\"1\""));

        Assert.Equal("ECR-REG-0422", error.ErrorCode);
        Assert.Contains("чотири", error.Message, StringComparison.Ordinal);
        Assert.Equal("err.ECR-REG-0422.unknownRuleKind", error.Details?["messageKey"]);
        Assert.Equal("ValidityWindow", error.Details?["ruleKind"]);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "A4-03")]
    public async Task Вираз_правила_довший_за_колонку_422_ще_до_запису()
    {
        // A4-03: cfg.RegistryRuleDef.Expression — 4000 символів; довший вираз давав 500 (SQL truncated).
        var request = Request(rules:
        [
            new RegistryRuleSaveDto(
                null, "TooLong", "Expression", new string('1', 4001), "Error", Text("задовге"), null, true),
        ]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", request, default, "\"1\""));

        Assert.Equal("err.ECR-REQ-0422.expressionTooLong", error.Details?["messageKey"]);
        Assert.Equal("4000", error.Details?["max"]);
        Assert.Equal("4001", error.Details?["length"]);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Вид_наявного_правила_не_змінюється()
    {
        // ⛔ Параметри і предикат означають для кожного виду різне. Зміна виду
        // при збережених параметрах дала б правило, синтаксично ціле і таке,
        // що перевіряє не те.
        var request = Request(rules:
        [
            new RegistryRuleSaveDto(
                101, "IndicatorRequired", "Expression", "[Type] = 'Emission'", "Error",
                Text("обов'язково"), null, true),
        ]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", request, default, "\"1\""));

        Assert.Equal("ECR-REG-0422", error.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Правило_якого_немає_в_запиті_вимикається_а_не_зникає()
    {
        // ⚠ Правило, що колись діяло, — єдине пояснення того, чому наявні
        // записи виглядають саме так. Видалене правило робить це пояснення
        // недоступним назавжди.
        var kept = _rules[0];
        var request = Request(rules:
        [
            new RegistryRuleSaveDto(
                kept.Id, kept.Code, kept.RuleKind.ToString(), kept.Expression,
                kept.Severity.ToString(), kept.MessageL10n, null, true),
        ]);

        await Saves().HandleAsync("PERMIT", request, default, "\"1\"");

        Assert.True(_rules[0].IsActive);
        Assert.All(_rules.Skip(1), r => Assert.False(r.IsActive));
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Поле_довідника_не_видаляється()
    {
        // ⛔ `dic.RegistryValue` посилається на поле зовнішнім ключем, і
        // видалення поля означало б видалення значень — те саме тихе зникнення
        // історії, від якого захищає `ФВ-8.6`.
        var request = Request(fields: Fields().Take(3).ToList());

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", request, default, "\"1\""));

        Assert.Equal("ECR-REG-0422", error.ErrorCode);
        Assert.Equal("err.ECR-REG-0422.fieldRemoved", error.Details?["messageKey"]);
        Assert.Equal("1", error.Details?["missingCount"]);
        Assert.Equal(4, _permits.Fields.Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Код_і_тип_наявного_поля_не_змінюються()
    {
        // ⛔ Код — те, чим на поле посилаються вирази і мапінг; тип — те, як
        // читається колонка `dic.RegistryValue`. Обидва перетлумачують уже
        // збережені значення.
        var renamed = Fields();
        renamed[0] = renamed[0] with { Code = "PermitNumber" };

        var code = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", Request(fields: renamed), default, "\"1\""));
        Assert.Equal("ECR-REG-0422", code.ErrorCode);
        Assert.Equal("err.ECR-REG-0422.fieldCodeImmutable", code.Details?["messageKey"]);

        var retyped = Fields();
        retyped[3] = retyped[3] with { DataType = "String" };

        var type = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", Request(fields: retyped), default, "\"1\""));
        Assert.Equal("ECR-REG-0422", type.ErrorCode);
        Assert.Equal("err.ECR-REG-0422.fieldTypeImmutable", type.Details?["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Нове_поле_не_може_бути_обовʼязковим_одразу()
    {
        // ⚠ Наявні записи його не мають, і вимога значення зробила б увесь
        // довідник недійсним у мить збереження. RT-11: відмова — саме через
        // наявні записи; у порожньому довіднику нове поле може бути обов'язковим.
        _registries.ListEntriesAsync(PermitsId, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<Ecr.Domain.Entities.Dictionaries.RegistryEntry>>(
                [new Ecr.Domain.Entities.Dictionaries.RegistryEntry(PermitsId, EcrCode.Create("P1"), Text("P1"))]);

        var fields = Fields();
        fields.Add(new RegistryFieldSaveDto(
            null, "HazardClass", Text("Клас небезпеки"), "Int", 5,
            IsRequired: true, IsKey: false, LookupRegistryDefId: null, UnitId: null));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", Request(fields: fields), default, "\"1\""));

        Assert.Equal("ECR-REG-0422", error.ErrorCode);
        Assert.Equal("err.ECR-REG-0422.newFieldRequired", error.Details?["messageKey"]);
        Assert.Equal("HazardClass", error.Details?["fieldCode"]);
        Assert.Equal(4, _permits.Fields.Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Опис_без_ключового_поля_відхиляється()
    {
        // ⛔ Бізнес-ключ запису не було б із чого скласти: ані зіставити з
        // зовнішнім джерелом, ані впізнати між версіями.
        //
        // Ключовість наявного поля не змінюється взагалі (див.
        // `RegistryFieldDef.Update`), тому перевірка чіпляється за довідник,
        // у якому ключового поля не було з самого початку.
        var bare = Definition("BARE", 6);
        AddField(bare, 61, "Name", CellDataType.String, ordinal: 1, isKey: false);
        _registries.FindDefinitionAsync("BARE", Arg.Any<CancellationToken>()).Returns(bare);
        _registries.ListRulesAsync(6, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RegistryRuleDef>>([]);

        var request = new SaveRegistryDefinitionDto(
            [
                new RegistryFieldSaveDto(
                    61, "Name", Text("Назва"), "String", 1, false, false, null, null),
            ],
            [],
            "перевірка ключа");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("BARE", request, default, "\"1\""));

        Assert.Equal("ECR-REG-0422", error.ErrorCode);
        Assert.Equal("err.ECR-REG-0422.noKeyField", error.Details?["messageKey"]);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "ФВ-14.7")]
    public async Task Причина_зміни_обовʼязкова()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", Request(reason: "   "), default, "\"1\""));

        Assert.Equal("ECR-REG-0422", error.ErrorCode);
        Assert.Equal("err.ECR-REG-0422.definitionReasonRequired", error.Details?["messageKey"]);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Збереження_піднімає_версію_опису_і_пише_нове_правило_в_журнал()
    {
        // ⛔ Знімок «після» береться з ПАМ'ЯТІ: щойно додане правило ще не
        // збережене, і повторне читання бази віддало б стан «до» під виглядом
        // стану «після» — журнал, який мовчки бреше саме там, де змін
        // найбільше.
        var rules = _rules
            .Select(r => new RegistryRuleSaveDto(
                r.Id, r.Code, r.RuleKind.ToString(), r.Expression, r.Severity.ToString(),
                r.MessageL10n, r.ParametersJson, r.IsActive))
            .ToList();

        rules.Add(new RegistryRuleSaveDto(
            null, "LimitBelowCap", "Expression", "[Limit] < 1000", "Warning",
            Text("ліміт завеликий"), null, true));

        var version = await Saves().HandleAsync(
            "PERMIT", Request(rules: rules, reason: "додано стелю ліміту"), default, "\"1\"");

        Assert.Equal(2, version);
        Assert.Equal(2, _permits.DefinitionVersion);

        var record = Assert.Single(_audit.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteStructureChangeAsync))
            .Select(c => (StructureChangeRecord)c.GetArguments()[0]!));

        Assert.Equal("SaveDefinition", record.Operation);
        Assert.Equal("додано стелю ліміту", record.ChangeReason);
        Assert.DoesNotContain("LimitBelowCap", record.OldJson, StringComparison.Ordinal);
        Assert.Contains("LimitBelowCap", record.NewJson, StringComparison.Ordinal);
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_history_longer_than_the_list_says_that_it_is_a_part()
    {
        var changes = 0;
        _auditReader.ReadStructureChangesAsync(
                Arg.Any<IReadOnlyList<string>>(), Arg.Is(PermitsId), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<StructureChangeView>>(c =>
            [
                .. Enumerable.Range(0, Math.Min(changes, c.ArgAt<int>(2)))
                    .Select(i => new StructureChangeView(Now.AddMinutes(-i), "cfg.RegistryDef", PermitsId, "SaveDefinition", "{}", "{}", "edit", 9)),
            ]);
        _auditReader.ReadRegistrySetSwitchesAsync("PERMIT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<StructureChangeView>>([]);

        changes = 10_000;
        var cut = await History().HandleAsync("PERMIT", default);
        Assert.Equal(new Ecr.Application.Common.ListPart(cut.Items.Count, null), cut.Part);

        changes = cut.Items.Count;
        var whole = await History().HandleAsync("PERMIT", default);
        Assert.Equal(changes, whole.Items.Count);
        Assert.Null(whole.Part);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Історія_показує_власні_зміни_і_перемикання_свого_набору()
    {
        // ⛔ Перемикання master пишеться ОДНИМ записом на весь набір із
        // `EntityId = 0` (`ФВ-13.10`). Історія довідника без нього неповна, а
        // з чужим набором — брехлива.
        _auditReader.ReadStructureChangesAsync(
                Arg.Is<IReadOnlyList<string>>(t => t.Count == 2), Arg.Is(PermitsId),
                Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<StructureChangeView>>(
            [
                new StructureChangeView(
                    Now, "cfg.RegistryDef", PermitsId, "SaveDefinition", "{}", "{}", "правка", 9),
            ]);

        _auditReader.ReadRegistrySetSwitchesAsync("PERMIT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<StructureChangeView>>(
            [
                new StructureChangeView(
                    Now.AddDays(-1), "cfg.RegistryDef", 0, "SwitchSourceSet", null,
                    """{"sourceKind":"Local","registryCodes":["PERMIT","WATER_BODY"]}""",
                    "перехід", 9),

                // ⚠ Чужий набір: код `PERMIT_TYPE` містить підрядок `PERMIT`, і
                // саме тому фільтр іде по РОЗІБРАНОМУ JSON, а не по підрядку.
                new StructureChangeView(
                    Now.AddDays(-2), "cfg.RegistryDef", 0, "SwitchSourceSet", null,
                    """{"sourceKind":"External","registryCodes":["PERMIT_TYPE"]}""",
                    "чуже", 9),
            ]);

        var history = (await History().HandleAsync("PERMIT", default)).Items;

        Assert.Equal(2, history.Count);
        Assert.Equal("SaveDefinition", history[0].Operation);
        Assert.Equal("SwitchSourceSet", history[1].Operation);
        Assert.DoesNotContain(history, h => h.ChangeReason == "чуже");
    }

    /// <summary>
    /// S18: запис перемикання набору називає й сусідів; довідник під забороною для викликача з нього
    /// прибирається — і з <c>registryCodes</c>, і з <c>registries</c>.
    /// </summary>
    /// <remarks>
    /// Мутаційний доказ: повернути <c>c.NewJson</c> без <c>Redact</c> → тест червоний; не прибирати
    /// об'єкти з <c>code</c> (лише рядки) → тест червоний на <c>OldJson</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Історія_не_називає_сусіда_по_набору_під_забороною()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = 9 }
                .Permission("Registry.View")
                .Deny(ResourceKind.Registry, SubstancesId)
                .Build());
        _auditReader.ReadRegistrySetSwitchesAsync("PERMIT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<StructureChangeView>>(
            [
                new StructureChangeView(
                    Now, "cfg.RegistryDef", 0, "SwitchSourceSet",
                    """{"registries":[{"code":"PERMIT","from":"Local"},{"code":"SUBSTANCE","from":"Local"}]}""",
                    """{"sourceKind":"External","registryCodes":["PERMIT","SUBSTANCE"]}""",
                    "перехід", 9),
            ]);

        var history = (await History().HandleAsync("PERMIT", default)).Items;

        var entry = Assert.Single(history);
        Assert.DoesNotContain("SUBSTANCE", entry.NewJson, StringComparison.Ordinal);
        Assert.DoesNotContain("SUBSTANCE", entry.OldJson, StringComparison.Ordinal);
        Assert.Contains("\"PERMIT\"", entry.NewJson, StringComparison.Ordinal);
        Assert.Contains("\"PERMIT\"", entry.OldJson, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Одиниця_вимірювання_наявного_поля_ЗМІНЮЄТЬСЯ()
    {
        // ⛔ Аудит 2026-09-16, §4.3. `target.MeasureIn(...)` викликався лише для
        // НОВИХ полів, тож виправлення одиниці наявного поля (типовий випадок:
        // поле лімітів помилково має «кг» замість «т») проходило успішно — 200,
        // нова DefinitionVersion, аудит навіть відображав намір нового
        // значення — а `target.UnitId` фактично не змінювався. Усі споживачі
        // нижче (перевірки сумісності одиниць, відображення) далі брали старе,
        // неправильне значення без жодної помилки.
        //
        // ⚠ `UnitId` серед заморожених полів `RegistryFieldDef.Update` НЕ
        // перелічений, а `MeasureIn` — на відміну від `MarkKey`/`PointTo`, явно
        // позначених «⚠ Лише під час створення» — обмеження не має. Домен це
        // дозволяв; обробник просто не кликав.
        const int Kilogram = 1;
        const int Tonne = 8;

        var limit = _permits.Fields.Single(f => f.Code == "Limit");
        limit.MeasureIn(Kilogram);
        Assert.Equal(Kilogram, limit.UnitId);

        var fields = Fields();
        var index = fields.FindIndex(f => f.Code == "Limit");
        fields[index] = fields[index] with { UnitId = Tonne };

        await Saves().HandleAsync("PERMIT", Request(fields: fields), default, "\"1\"");

        Assert.Equal(Tonne, _permits.Fields.Single(f => f.Code == "Limit").UnitId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Directive", "HSE301-U1")]
    public async Task Неіснуюча_одиниця_поля_422_з_ключем_і_опис_не_зберігається(bool newField)
    {
        // ⛔ HSE301 U1 (аудит C6 п.1). Доти UnitId поля не звірявся ні з чим: ключа на
        // uom.Unit не було, і описка в номері одиниці записувалась мовчки. Тепер ключ
        // FK_RegField_Unit є — без перевірки в обробнику та сама описка дала б голий
        // 500 на 547. І наявне поле (зміна одиниці), і нове — обидва шляхи.
        // Мутація: прибрати виклик RequireKnownUnitsAsync → сюди не приходить
        // BusinessRuleException, SaveChanges викликається — червоне.
        const int Missing = 777;

        var fields = Fields();
        if (newField)
        {
            fields.Add(new RegistryFieldSaveDto(
                null, "Volume", Text("Volume"), nameof(CellDataType.Decimal), 5,
                IsRequired: false, IsKey: false, LookupRegistryDefId: null, UnitId: Missing));
        }
        else
        {
            var index = fields.FindIndex(f => f.Code == "Limit");
            fields[index] = fields[index] with { UnitId = Missing };
        }

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Saves().HandleAsync("PERMIT", Request(fields: fields), default, "\"1\""));

        Assert.Equal("ECR-REG-0422", error.ErrorCode);
        Assert.Equal("err.ECR-REG-0422.unknownUnit", error.Details!["messageKey"]);
        Assert.Equal(newField ? "Volume" : "Limit", error.Details["fieldCode"]);
        Assert.Equal("777", error.Details["unitId"]);

        // Відмова ДО запису: ні журналу, ні збереження, одиниця поля не змінена.
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteStructureChangeAsync(
            Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>());
        Assert.Null(_permits.Fields.Single(f => f.Code == "Limit").UnitId);
        Assert.DoesNotContain(_permits.Fields, f => f.Code == "Volume");
    }

    private GetRegistryDefinitionHandler Definitions() => new(_registries, _keys, _access, _user);

    private GetRegistryHistoryHandler History() => new(_registries, _auditReader, _access, _user);

    /// <summary>A rule whose field name is computed may read a retired field: it is not saved.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_rule_with_a_computed_field_name_is_refused_while_a_field_is_retired()
    {
        AddField(_permits, 45, "Note", CellDataType.String, ordinal: 5);
        _permits.Fields.Single(f => f.Id == 45).Retire(9, Now);
        var rules = Request().Rules.ToList();
        rules.Add(new RegistryRuleSaveDto(
            null, "Computed", "Expression", "REGFIELD(THIS, REGFIELD(THIS, 'Number')) <> ''", "Error", Text("m"), null, true));
        var save = new SaveRegistryDefinitionHandler(
            _registries, _uow, _audit, _access, _user, _clock, _units, _keys,
            new Ecr.Application.Registries.Keys.RegistryKeyService(_keys, _uow),
            new Ecr.Application.Registries.Rules.RegistryRuleCompiler(new Ecr.Expressions.Parsing.Parser()));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => save.HandleAsync("PERMIT", Request(rules: rules), default, "\"1\""));

        Assert.Equal("err.ECR-REG-0422.publishMayReadRetired", error.Details?["messageKey"]);
    }

    /// <summary>A computed name may reach another registry: neither it nor its field is named to who may not see it.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_retired_field_of_another_registry_is_named_only_to_who_may_see_it(bool sees)
    {
        AddField(_substances, 51, "Hazard", CellDataType.String, ordinal: 1);
        _substances.Fields.Single(f => f.Id == 51).Retire(9, Now);
        DenySubstances(!sees);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(SaveComputedRuleAsync);

        Assert.Equal("err.ECR-REG-0422.publishMayReadRetired" + (sees ? string.Empty : "Hidden"), error.Details!["messageKey"]);
        Assert.Equal("PERMIT.Computed", error.Details["reader"]);
        var told = error.Message + " " + string.Join(' ', error.Details.Values);
        Assert.Equal(sees, told.Contains("SUBSTANCE", StringComparison.Ordinal));
        Assert.Equal(sees, told.Contains("Hazard", StringComparison.Ordinal));
    }

    /// <summary>The same for the refusal when another registry was changed in the meantime.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_registry_changed_in_the_meantime_is_named_only_to_who_may_see_it(bool sees)
    {
        _registries.LockDefinitionIsStaleAsync(SubstancesId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        DenySubstances(!sees);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(SaveComputedRuleAsync);

        Assert.Equal("err.ECR-REG-0409.definitionChanged" + (sees ? string.Empty : "Hidden"), error.Details!["messageKey"]);
        var told = error.Message + " " + string.Join(' ', error.Details.Values);
        Assert.Equal(sees, told.Contains("SUBSTANCE", StringComparison.Ordinal));
    }

    private Task SaveComputedRuleAsync()
    {
        var rules = Request().Rules.ToList();
        rules.Add(new RegistryRuleSaveDto(
            null, "Computed", "Expression", "REGFIELD(THIS, REGFIELD(THIS, 'Number')) <> ''", "Error", Text("m"), null, true));
        return new SaveRegistryDefinitionHandler(
            _registries, _uow, _audit, _access, _user, _clock, _units, _keys,
            new Ecr.Application.Registries.Keys.RegistryKeyService(_keys, _uow),
            new Ecr.Application.Registries.Rules.RegistryRuleCompiler(new Ecr.Expressions.Parsing.Parser()))
            .HandleAsync("PERMIT", Request(rules: rules), default, "\"1\"");
    }

    private void DenySubstances(bool deny)
    {
        var builder = new AccessBuilder { UserId = 9 }
            .Permission("Registry.View").Permission("Registry.EditDefinition").Permission("Registry.Publish");
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns((deny ? builder.Deny(ResourceKind.Registry, SubstancesId) : builder).Build());
    }

    private SaveRegistryDefinitionHandler Saves()
        => new(_registries, _uow, _audit, _access, _user, _clock, _units, _keys,
            new Ecr.Application.Registries.Keys.RegistryKeyService(_keys, _uow));

    private void Allow(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = 9 };
        foreach (var permission in permissions)
        {
            builder = builder.Permission(permission);
        }

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }

    /// <summary>Поля довідника у формі, яку надсилає конструктор.</summary>
    private List<RegistryFieldSaveDto> Fields()
        => [.. _permits.Fields
            .OrderBy(f => f.Ordinal)
            .Select(f => new RegistryFieldSaveDto(
                f.Id, f.Code, f.NameL10n, f.DataType.ToString(), f.Ordinal,
                f.IsRequired, f.IsKey, f.RefRegistryDefId, f.UnitId))];

    private SaveRegistryDefinitionDto Request(
        List<RegistryFieldSaveDto>? fields = null,
        List<RegistryRuleSaveDto>? rules = null,
        string reason = "правка опису")
        => new(
            fields ?? Fields(),
            rules ?? [.. _rules.Select(r => new RegistryRuleSaveDto(
                r.Id, r.Code, r.RuleKind.ToString(), r.Expression, r.Severity.ToString(),
                r.MessageL10n, r.ParametersJson, r.IsActive))],
            reason);

    private static RegistryDef Definition(string code, int id)
    {
        var definition = new RegistryDef(
            EcrCode.Create(code), Text(code), isTemporal: true);

        SetId(definition, id);
        return definition;
    }

    private static void AddField(
        RegistryDef definition,
        int id,
        string code,
        CellDataType dataType,
        int ordinal,
        bool isKey = false,
        int? refRegistry = null)
    {
        var field = new RegistryFieldDef(
            definition.Id, EcrCode.Create(code), Text(code), dataType, ordinal);

        SetId(field, id);
        field.MarkKey(isKey);
        field.PointTo(refRegistry);
        definition.AddField(field);
    }

    private static RegistryRuleDef Rule(int id, string code, RegistryRuleKind kind, string expression)
    {
        var rule = new RegistryRuleDef(
            PermitsId, EcrCode.Create(code), kind, expression, ValidationSeverity.Error, Text(code));

        SetId(rule, id);
        return rule;
    }

    private static LocalizedText Text(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Ідентифікатор дає база; у тестах його призначаємо руками.</summary>
    private static void SetId<T>(T entity, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(entity, id);
}
