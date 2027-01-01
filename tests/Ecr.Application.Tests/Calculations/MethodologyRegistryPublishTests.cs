// tests/Ecr.Application.Tests/Calculations/MethodologyRegistryPublishTests.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Common;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Graph;
using Ecr.Expressions.Parsing;
using Ecr.TestKit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// Публікація методології з функціями довідників (RT-23b, FEATURE-REGISTRY-TABLES §5.5
/// перевірки 15–21, §5.8): описка в довіднику, полі чи ключі — 422 з позицією;
/// <c>Legacy</c> + функції довідників — <c>ECR-CALC-0433</c>; ребра <c>cfg.RegistryUse</c>
/// переписуються.
/// </summary>
/// <remarks>
/// Мутаційні докази (виміряно 2026-09-30, кожен окремо, потім відкочено):
/// <list type="bullet">
/// <item>прибрати виклик <c>MethodologyRegistryChecks.FindInvalidReferences</c> з
/// <c>PublishMethodologyHandler</c> — червоні 7: усі відмови 15–19 і попередження 21а;</item>
/// <item>у <c>MethodologyRegistryChecks.FormulaRegistries</c> не додавати формулу за
/// <c>REGFIND</c> — червоні 4: <c>Описка_в_полі_REGFIELD_від_формули_запису_422_з_позицією</c>,
/// <c>Запис_в_арифметиці_422</c>, <c>Одиниця_поля_довідника_…</c>, <c>Ребра_версії_…</c>;</item>
/// <item>прибрати <c>RejectExtensionFunctions</c> — червоні обидва
/// <c>Legacy_з_функцією_довідника_ECR_CALC_0433</c>;</item>
/// <item>не передавати форми довідників у <c>MethodologyUnitContext</c> — червоний
/// <c>Одиниця_поля_довідника_бере_участь_у_перевірці_одиниць</c>;</item>
/// <item>у <c>RegistryShapeCatalog.From</c> не заповнювати ключі — червоні 8, серед них
/// <c>REGFIND_з_неповним_ключем_422</c> і <c>Формули_форми_301_…_публікуються</c>;</item>
/// <item>не писати ребро <c>ROW.a.b</c> у <c>MethodologyRegistryChecks.Uses</c> — червоний
/// <c>Ребра_версії_переписуються_формулами_з_полями</c>;</item>
/// <item>не кликати <c>ReplaceRegistryUsesAsync</c> після графа — червоні 3:
/// <c>Ребра_версії_…</c>, <c>Версія_без_довідників_прибирає_старі_ребра</c>,
/// <c>Legacy_без_функцій_довідника_…</c>.</item>
/// </list>
/// ⚠ Запис ребер у SQL (<c>RegistryUseStore</c>) і тест
/// <c>Публікація_записує_використання</c> — окремий крок на реальній БД; тут — порт у пам'яті.
/// </remarks>
public sealed partial class MethodologyRegistryPublishTests
{
    private const int Author = 7;
    private const int Reviewer = 9;
    private const int VersionId = 71;
    private const int OwnerId = 6;
    private const int Tonne = 8;
    private const int Kilogram = 3;
    private const int GramPerMol = 30;
    private const byte Mass = 1;

    private const int Stream = 101;
    private const int Component = 102;
    private const int StreamCase = 103;
    private const int GasComposition = 104;

    private static readonly DateTime Now = new(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly From = new(2026, 10, 1);

    private readonly IMethodologyStore _store = Substitute.For<IMethodologyStore>();
    private readonly ICalculationBindingStore _bindings = Substitute.For<ICalculationBindingStore>();
    private readonly ICalculationModule _module = Substitute.For<ICalculationModule>();
    private readonly IFormulaEngine _formulas = Substitute.For<IFormulaEngine>();
    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly IRegistryKeyStore _keys = Substitute.For<IRegistryKeyStore>();
    private readonly InMemoryRegistryUseStore _uses = new();

    private readonly MethodologyVersion _version;

    private readonly List<MethodologyConstant> _constants =
    [
        new(VersionId, EcrCode.Create("M_S"), 32.064m, GramPerMol),
        new(VersionId, EcrCode.Create("M_CO2"), 44.00m, GramPerMol),
        new(VersionId, EcrCode.Create("A"), 5m, Tonne),
    ];

    public MethodologyRegistryPublishTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(Reviewer);
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Profile());

        var methodology = new Methodology(EcrCode.Create("HSE301"), Text("Flare"));
        SetId(methodology, OwnerId);

        _version = new MethodologyVersion(OwnerId, "1.0.0", CalculationLevel.Configuration, Author, Now);
        _version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        SetId(_version, VersionId);
        methodology.AddVersion(_version);

        _store.FindByVersionAsync(VersionId, Arg.Any<CancellationToken>()).Returns(methodology);
        _store.GetTestCasesAsync(VersionId, Arg.Any<CancellationToken>()).Returns(TestCases());
        _store.GetConstantsAsync(VersionId, Arg.Any<CancellationToken>()).Returns(_ => _constants);
        _store.GetOutputsAsync(VersionId, Arg.Any<CancellationToken>()).Returns(new List<MethodologyOutput>());
        _store.GetRulesAsync(VersionId, Arg.Any<CancellationToken>()).Returns(new List<MethodologyRule>());
        _store.ResolveImportsAsync(VersionId, From, Arg.Any<CancellationToken>())
              .Returns(new List<MethodologyLibrary>());
        _bindings.ListAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<CalculationBinding>());
        _units.GetAsync(Arg.Any<CancellationToken>()).Returns(Catalogue());

        _module.ExecuteAsync(Arg.Any<CalculationInput>(), Arg.Any<CancellationToken>())
               .Returns(call => Output(call.Arg<CalculationInput>()));

        var engine = new RealFormulaEngine();
        _formulas.Parse(Arg.Any<string>(), Arg.Any<ExpressionDialect>())
                 .Returns(call => engine.Parse(call.ArgAt<string>(0), call.ArgAt<ExpressionDialect>(1)));
        _formulas.ExtractDependencies(
                     Arg.Any<ParsedExpression>(),
                     Arg.Any<TemplateVersionSnapshot?>(),
                     Arg.Any<DependencyContext>())
                 .Returns(call => engine.ExtractDependencies(
                     call.ArgAt<ParsedExpression>(0),
                     call.ArgAt<TemplateVersionSnapshot?>(1),
                     call.ArgAt<DependencyContext>(2)));
        _formulas.BuildEvaluationOrder(Arg.Any<IReadOnlyList<FormulaNode>>())
                 .Returns(call => new OrderingResult(
                     true, call.Arg<IReadOnlyList<FormulaNode>>().Select(n => n.FormulaDefId).ToList(), null));

        Registries();
    }

    /// <summary>Формули форми 301 (§5.6) на описаних довідниках публікуються.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Формули_форми_301_на_описаних_довідниках_публікуються()
    {
        Formulas(Hse301());

        var diff = await Publish();

        Assert.True(_version.IsPublished);
        Assert.DoesNotContain(diff.Warnings ?? [], w => w.Contains("GAS_COMPOSITION", StringComparison.Ordinal));
    }

    /// <summary>Приймання RT-23b: описка в полі — 422 з позицією, версія не публікується.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Описка_в_полі_ROW_422_з_позицією()
    {
        const string mu = "REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.MOL_PCT * ROW.COMPONENT.WM) / 100";
        Formulas(Hse301(("MU", mu)));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-4222", error.ErrorCode);
        Assert.Equal("expr.registryFieldUnknown", error.Details!["messageKey"]);
        Assert.Equal("MU", error.Details["formula"]);
        Assert.Equal("COMPONENT", error.Details["registry"]);
        Assert.Equal("WM", error.Details["field"]);
        Assert.Equal(mu.IndexOf("ROW.COMPONENT.WM", StringComparison.Ordinal).ToString(CultureInfo.InvariantCulture), error.Details["position"]);
        Assert.False(_version.IsPublished);
        Assert.Equal(0, _uses.Replacements);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Невідомий_довідник_422_з_позицією_літерала()
    {
        const string mu = "REGSUM('GAS_COMPOSITON', ROW.MOL_PCT > 0, ROW.MOL_PCT) / 100";
        Formulas([Formula(1, "MU", mu)]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-4222", error.ErrorCode);
        Assert.Equal("expr.registryUnknown", error.Details!["messageKey"]);
        Assert.Equal("GAS_COMPOSITON", error.Details["registry"]);
        Assert.Equal(mu.IndexOf("'GAS_COMPOSITON'", StringComparison.Ordinal).ToString(CultureInfo.InvariantCulture), error.Details["position"]);
        Assert.False(_version.IsPublished);
    }

    /// <remarks>
    /// ⚠ <c>!CASE</c> — запис <c>STREAM_CASE</c> лише тому, що формула <c>CASE</c> — це
    /// <c>REGFIND</c> по ньому. Без цього зв'язку <c>REGFIELD(!CASE, …)</c> не мав би
    /// довідника, і описка пройшла б мовчки (Д-5).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Описка_в_полі_REGFIELD_від_формули_запису_422_з_позицією()
    {
        const string sound = "91.5 * Sqrt(1.3 * (273 + REGFIELD(!CASE, 'T_CC')))";
        Formulas(Hse301(("W_SOUND", sound)));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-4222", error.ErrorCode);
        Assert.Equal("expr.registryFieldUnknown", error.Details!["messageKey"]);
        Assert.Equal("W_SOUND", error.Details["formula"]);
        Assert.Equal("STREAM_CASE", error.Details["registry"]);
        Assert.Equal("T_CC", error.Details["field"]);
        Assert.Equal(sound.IndexOf("T_CC", StringComparison.Ordinal).ToString(CultureInfo.InvariantCulture), error.Details["position"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task REGFIND_з_неповним_ключем_422()
    {
        Formulas(Hse301(("CASE", "REGFIND('STREAM_CASE', @Stream)")));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-0422", error.ErrorCode);
        Assert.Equal("expr.registryKeyArity", error.Details!["messageKey"]);
        Assert.Equal("2", error.Details["expected"]);
        Assert.Equal("1", error.Details["actual"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Запис_в_арифметиці_422()
    {
        Formulas(Hse301(("MU", "!CASE * 2")));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-4222", error.ErrorCode);
        Assert.Equal("expr.entryRefMisuse", error.Details!["messageKey"]);
        Assert.Equal("MU", error.Details["formula"]);
    }

    /// <summary>F426: the text of each refusal depends on whether the publisher may see the registry; the place is always told.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [InlineData("MU", "REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.COMPONENT.WM) / 100", "expr.registryFieldUnknown", "COMPONENT", null)]
    [InlineData("MU", "REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.MOL_PCT.X) / 100", "expr.registryFieldNotLookup", "GAS_COMPOSITION", null)]
    [InlineData("CASE", "REGFIND('STREAM_CASE', @Stream)", "expr.registryKeyArity", "STREAM_CASE", "CASE_NAME")]
    [InlineData("CASE", "REGFIND('STREAM_CASE', @Stream, 5)", "expr.registryKeyPartType", "STREAM_CASE", "CASE_NAME")]
    [InlineData("CASE", "REGFIND('STREAM_CASE', 5, 'A')", "expr.registryKeyPartType", "STREAM_CASE", "STREAM")]
    [InlineData("MU", "!CASE * 2", "expr.entryRefMisuse", "STREAM_CASE", null)]
    public async Task F426_text_of_a_refused_reference(string formula, string expression, string key, string registry, string? keyField)
    {
        Formulas(Hse301((formula, expression)));

        var full = await Assert.ThrowsAsync<BusinessRuleException>(Publish);
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Profile(seesRegistries: false));
        var shorter = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal(key, full.Details!["messageKey"]);
        Assert.Equal(registry, full.Details["registry"]);
        Assert.Equal(key + "Hidden", shorter.Details!["messageKey"]);
        Assert.Equal(formula, shorter.Details["formula"]);
        Assert.Equal(full.Details["position"], shorter.Details["position"]);
        var told = shorter.Message + System.Text.Json.JsonSerializer.Serialize(shorter.Details);
        Assert.DoesNotContain(registry, told, StringComparison.Ordinal);
        if (keyField is not null)
        {
            Assert.DoesNotContain(keyField, told, StringComparison.Ordinal);
        }
    }

    /// <summary>F426: the rights to registries are read only for a refusal: a version without faults costs what it did before.</summary>
    /// <param name="refused">The formula has a slip.</param>
    /// <param name="profiles">How many times the profile is read: by the check of the grants in the saving transaction, or by the refusal before it.</param>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task F426_rights_are_read_only_for_a_refusal(bool refused, int profiles)
    {
        Formulas(refused ? [Formula(1, "MU", "REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.COMPONENT.WM) / 100")] : Hse301());
        _access.ClearReceivedCalls();

        var error = await Record.ExceptionAsync(Publish);

        Assert.Equal(refused, error is BusinessRuleException);
        await _access.Received(profiles).BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <summary>F426: a code that is written in the formula and does not exist is told to everybody: it is a slip of the pen.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task F426_a_written_code_that_does_not_exist_is_told()
    {
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Profile(seesRegistries: false));
        Formulas([Formula(1, "MU", "REGSUM('GAS_COMPOSITON', ROW.MOL_PCT > 0, ROW.MOL_PCT) / 100")]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("expr.registryUnknown", error.Details!["messageKey"]);
        Assert.Equal("GAS_COMPOSITON", error.Details["registry"]);
    }

    /// <summary>Перелік — усі описки версії, а не перша.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Відмова_називає_всі_описки_версії()
    {
        Formulas(Hse301(
            ("MU", "REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.MOL_PCT * ROW.COMPONENT.WM) / 100"),
            ("S_WT", "CST.M_S * REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.COMPONENT.NS * ROW.MOL_PCT) / !MU")));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("2", error.Details!["count"]);
        Assert.Contains("«MU»", error.Message, StringComparison.Ordinal);
        Assert.Contains("«S_WT»", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Приймання RT-23b (AC-9): функція довідника в <c>Legacy</c> — <c>ECR-CALC-0433</c>, а
    /// не перевірка полів: чинний рушій довідників не бачив, відтворювати нема чого.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    [InlineData("Ln(REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.MOL_PCT) / 100)")]
    [InlineData("Ln(REGFIND('STREAM_CASE', @Stream, @HmbCase))")]
    public async Task Legacy_з_Ln_навіть_разом_з_довідником_ECR_CALC_0433(string expression)
    {
        // ✎ D-426: REG* у Legacy дозволені; відмова лишається для Ln/ifs/CONVERT/SUBSTANCE.
        _version.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        Formulas(Hse301(("MU", expression)));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-CALC-0433", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-0433.legacyExtensionFunction", error.Details!["messageKey"]);
        Assert.Contains("Ln", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("REGSUM", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("REGFIND", error.Message, StringComparison.Ordinal);
        Assert.False(_version.IsPublished);
    }

    /// <summary>✎ D-426: функція довідника у Legacy публікується (раніше — ECR-CALC-0433).</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    [InlineData("REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.MOL_PCT) / 100")]
    [InlineData("REGFIELD(REGFIND('STREAM_CASE', @Stream, @HmbCase), 'T_C')")]
    public async Task Legacy_з_функцією_довідника_публікується_D426(string expression)
    {
        _version.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        Formulas(Hse301(("MU", expression)));

        await Publish();

        Assert.True(_version.IsPublished);
    }

    /// <summary>
    /// <c>Legacy</c> без функцій довідників публікується як до кроку: жодного звернення до
    /// сховищ довідників, ребра версії — порожня множина.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Legacy_без_функцій_довідника_публікується_без_звернень_до_довідників()
    {
        _version.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        Formulas([Formula(1, "M", "CST.A * 2")]);

        await Publish();

        Assert.True(_version.IsPublished);
        await _registries.DidNotReceiveWithAnyArgs().ListDefinitionsAsync(default);
        await _keys.DidNotReceiveWithAnyArgs().ListActiveKeysAsync(default, default);
        Assert.Equal(1, _uses.Replacements);
        Assert.Empty(_uses.Uses);
    }

    /// <summary>Фільтр без індексного шляху — попередження 21а, публікацію не зупиняє.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Фільтр_без_індексу_попередження_а_не_відмова()
    {
        Formulas([Formula(1, "TOTAL", "REGSUM('GAS_COMPOSITION', ROW.MOL_PCT > 0, ROW.MOL_PCT)")]);

        var diff = await Publish();

        Assert.True(_version.IsPublished);
        // Без каталогу — англійський запас, а не українська для всіх.
        var warning = Assert.Single(diff.Warnings ?? [], w => w.Contains("\"TOTAL\"", StringComparison.Ordinal)
                                                              && w.Contains("GAS_COMPOSITION", StringComparison.Ordinal));
        Assert.DoesNotMatch("[іїєґІЇЄҐа-яА-Я]", warning);
    }

    /// <summary>
    /// B30 AC-2: попередження 21а береться з каталогу мовою читача (ключ <c>publish.warning.registryScanUnindexed</c>
    /// з підставленим реченням <c>expr.registryScanUnindexed</c>), а не зашитою українською.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Попередження_фільтра_без_індексу_береться_з_каталогу_мовою_читача()
    {
        Formulas([Formula(1, "TOTAL", "REGSUM('GAS_COMPOSITION', ROW.MOL_PCT > 0, ROW.MOL_PCT)")]);
        var catalog = Substitute.For<IUiStringCatalog>();
        catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new UiStringCatalog("ru", 1, new Dictionary<string, string>
        {
            ["publish.warning.registryScanUnindexed"] = "Формула {formula} (позиция {position}): {message}",
            ["expr.registryScanUnindexed"] = "Фильтр {function} по справочнику «{registry}» без индекса.",
        }));

        var diff = await PublishWith(catalog);

        var warning = Assert.Single(diff.Warnings ?? [], w => w.Contains("GAS_COMPOSITION", StringComparison.Ordinal));
        Assert.StartsWith("Формула TOTAL (позиция ", warning, StringComparison.Ordinal);
        Assert.Contains("Фильтр REGSUM по справочнику «GAS_COMPOSITION» без индекса.", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("«TOTAL»", warning, StringComparison.Ordinal);
    }

    /// <summary>Перевірка 20: одиниця поля довідника бере участь у перевірці одиниць.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-16.7")]
    public async Task Одиниця_поля_довідника_бере_участь_у_перевірці_одиниць()
    {
        Formulas(Hse301(("W_SOUND", "REGFIELD(!CASE, 'T_C') + CST.A")));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-4223", error.ErrorCode);
        Assert.Equal("expr.unit.addNeedsConvert", error.Details!["messageKey"]);
        Assert.Equal("W_SOUND", error.Details["formula"]);
    }

    /// <summary>
    /// Ребра <c>cfg.RegistryUse</c> (§5.8): довідник цілком для <c>REGFIND</c>/агрегата,
    /// поля <c>ROW.a.b</c> — довідника області, <c>REGFIELD</c> — довідника запису; ребро
    /// попередньої редакції версії прибрано, чужі — лишились.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Ребра_версії_переписуються_формулами_з_полями()
    {
        _uses.Seed(RegistryUse.ForMethodologyFormula(VersionId, "OLD", Stream, "NAME"));
        _uses.Seed(RegistryUse.ForMethodologyFormula(VersionId + 1, "OTHER", Stream, null));
        Formulas(Hse301(("W_SOUND", "91.5 * Sqrt(1.3 * (273 + REGFIELD(!CASE, 'T_C')) / !MU)")));

        await Publish();

        var mine = _uses.Uses
            .Where(u => u.SourceId == VersionId)
            .Select(u => $"{u.FormulaCode}:{u.RegistryDefId}:{u.FieldPath}")
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            new[]
            {
                // fx-registry-use-complete: ROW.COMPONENT.* reads the components, a registry no formula names.
                $"{RegistryReadReasons.ThroughRegistry}:{Component}:",
                $"CASE:{StreamCase}:",
                $"EF_RAW:{GasComposition}:",
                $"EF_RAW:{GasComposition}:CASE",
                $"EF_RAW:{GasComposition}:COMPONENT.N_C",
                $"EF_RAW:{GasComposition}:MOL_PCT",
                $"MU:{GasComposition}:",
                $"MU:{GasComposition}:CASE",
                $"MU:{GasComposition}:COMPONENT.MW",
                $"MU:{GasComposition}:MOL_PCT",
                $"S_WT:{GasComposition}:",
                $"S_WT:{GasComposition}:CASE",
                $"S_WT:{GasComposition}:COMPONENT.N_S",
                $"S_WT:{GasComposition}:MOL_PCT",
                $"W_SOUND:{StreamCase}:T_C",
            },
            mine);
        Assert.Single(_uses.Uses, u => u.SourceId == VersionId + 1);
        Assert.All(_uses.Uses, u => Assert.Equal(RegistryUse.MethodologyVersionSource, u.SourceKind));
    }

    /// <summary>Версія, що перестала читати довідник, не лишає ребер попередньої редакції.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Версія_без_довідників_прибирає_старі_ребра()
    {
        _uses.Seed(RegistryUse.ForMethodologyFormula(VersionId, "MU", GasComposition, null));
        Formulas([Formula(1, "M", "CST.A * 2")]);

        await Publish();

        Assert.Empty(_uses.Uses);
    }

    /// <summary>
    /// L2-4: довідник, який читає ЛИШЕ правило категорії константи, фіксується ребром
    /// <c>cfg.RegistryUse</c> (код джерела — <c>CategoryRule</c>), як і для формули: інакше зміна
    /// довідника не позначала б результати версії застарілими (RT-19/RT-25).
    /// </summary>
    /// <remarks>
    /// Мутаційний доказ: не додавати правило в перелік для <c>ReplaceRegistryUsesAsync</c> —
    /// червоний цей тест.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Довідник_лише_у_правилі_категорії_дає_ребро_використання()
    {
        _uses.Seed(RegistryUse.ForMethodologyFormula(VersionId, "OLD", Stream, "NAME"));
        Formulas([Formula(1, "M", "CST.A * 2")]);
        _store.GetCategoryRuleAsync(VersionId, Arg.Any<CancellationToken>())
              .Returns("REGFIELD(REGFIND('STREAM_CASE', @Stream, @HmbCase), 'CASE_NAME')");

        await Publish();

        Assert.True(_version.IsPublished);
        var mine = _uses.Uses
            .Where(u => u.SourceId == VersionId)
            .Select(u => $"{u.FormulaCode}:{u.RegistryDefId}:{u.FieldPath}")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
            new[] { $"{MethodologyCategoryRuleChecks.RuleCode}:{StreamCase}:", $"{MethodologyCategoryRuleChecks.RuleCode}:{StreamCase}:CASE_NAME" },
            mine);
    }

    /// <summary>L2-4: описка в полі <c>REGFIELD</c> у правилі категорії ловиться публікацією, а не рядком розрахунку.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Описка_в_полі_REGFIELD_правила_категорії_422_з_позицією()
    {
        Formulas([Formula(1, "M", "CST.A * 2")]);
        const string rule = "REGFIELD(REGFIND('STREAM_CASE', @Stream, @HmbCase), 'NO_SUCH')";
        _store.GetCategoryRuleAsync(VersionId, Arg.Any<CancellationToken>()).Returns(rule);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-4222", error.ErrorCode);
        Assert.Equal("expr.registryFieldUnknown", error.Details!["messageKey"]);
        Assert.Equal(MethodologyCategoryRuleChecks.RuleCode, error.Details["formula"]);
        Assert.False(_version.IsPublished);
    }

    /// <summary>
    /// RC14 (L2-4): коли золотий прогін теж падає на тій самій описці (правило категорії дає
    /// <c>categoryRuleFailed</c>/#REF), користувач бачить названу відмову 4222 з позицією, а не
    /// відмову прогону — статичні перевірки довідників йдуть ДО golden.
    /// Мутація: повернути <c>ApplyEvaluationOrderAsync</c> після <c>JudgeAsync</c> — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Описка_REGFIELD_у_правилі_категорії_4222_навіть_коли_golden_падає_на_ній()
    {
        Formulas([Formula(1, "M", "CST.A * 2")]);
        _store.GetCategoryRuleAsync(VersionId, Arg.Any<CancellationToken>())
              .Returns("REGFIELD(REGFIND('STREAM_CASE', @Stream, @HmbCase), 'NO_SUCH')");
        _module.ExecuteAsync(Arg.Any<CalculationInput>(), Arg.Any<CancellationToken>())
               .ThrowsAsync(new BusinessRuleException(
                   "ECR-CALC-0422",
                   "categoryRuleFailed #REF",
                   new Dictionary<string, object?> { ["messageKey"] = "err.ECR-CALC-0422.categoryRuleFailed" }));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-4222", error.ErrorCode);
        Assert.False(_version.IsPublished);
    }

    /// <summary>
    /// RC14 (P3, форма Land): довідник приходить з <c>Lookup</c>-колонки прив'язаної таблиці
    /// (<c>REGFIELD(@Stream, …)</c> БЕЗ <c>REGFIND</c>). Описка в полі - 4222; правильне поле - публікація
    /// і ребро <c>cfg.RegistryUse</c>. Мутація: не передавати <c>argumentRegistries</c> - обидва тести червоніють.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task Описка_REGFIELD_від_Lookup_аргументу_без_REGFIND_422_4222()
    {
        LookupArgument();
        _store.GetCategoryRuleAsync(VersionId, Arg.Any<CancellationToken>()).Returns("REGFIELD(@Stream, 'NAMEX')");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(Publish);

        Assert.Equal("ECR-TMPL-4222", error.ErrorCode);
        Assert.Equal("expr.registryFieldUnknown", error.Details!["messageKey"]);
        Assert.False(_version.IsPublished);
    }

    /// <summary>RC14 (P3): коректне поле від Lookup-аргументу публікується й пише ребро використання довідника.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.18")]
    public async Task REGFIELD_від_Lookup_аргументу_публікується_і_пише_ребро()
    {
        LookupArgument();
        _store.GetCategoryRuleAsync(VersionId, Arg.Any<CancellationToken>()).Returns("REGFIELD(@Stream, 'NAME')");

        await Publish();

        Assert.True(_version.IsPublished);
        Assert.Contains(
            _uses.Uses.Where(u => u.SourceId == VersionId),
            u => u.RegistryDefId == Stream && u.FieldPath == "NAME");
    }

    private void LookupArgument()
    {
        Formulas([Formula(1, "M", "CST.A * 2")]);
        const int tableId = 5;
        _bindings.ListAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                 .Returns(new List<CalculationBinding> { new(tableId, 50, OwnerId, "OUT", "{}") });
        _bindings.ListColumnCodesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                 .Returns(new Dictionary<int, IReadOnlyList<string>> { [tableId] = ["Stream"] });
        _bindings.ListLookupRegistryCodesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                 .Returns(new Dictionary<string, string> { ["Stream"] = "STREAM" });
    }

    // ─────────────── MS x B179: цикл залежностей документів при публікації формульної версії ───────────────

    /// <summary>
    /// Методологія <see cref="OwnerId"/> читає документ шаблону 10 (DOCVALUE) і пише в шаблон
    /// <paramref name="writesInto"/>: якщо це 10 - цикл 10 - методологія - 10.
    /// </summary>
    private static DependencyGraphSnapshot CycleGraph(int writesInto)
        => DependencyGraphAssembler.Assemble(new DependencyGraphInputs(
            "r",
            new Dictionary<int, string> { [10] = "HSE400", [30] = "REPORT" },
            new Dictionary<int, string>(),
            new Dictionary<int, string> { [OwnerId] = "HSE301" },
            [],
            [],
            [new MethodologyTemplateWrite(OwnerId, writesInto, 900, "t")],
            [],
            [])
        {
            MethodologyDocumentReads = [new MethodologyDocumentRead(OwnerId, VersionId, 10, "M", PeriodScope.Year)],
        });

    /// <summary>Граф: перший виклик <c>GetFreshAsync</c> - «до зміни», далі - «після» (усередині транзакції публікації).</summary>
    private static IDependencyGraphProvider GraphProvider(DependencyGraphSnapshot before, DependencyGraphSnapshot after)
    {
        var provider = Substitute.For<IDependencyGraphProvider>();
        provider.GetFreshAsync(Arg.Any<CancellationToken>()).Returns(before, after);
        return provider;
    }

    private Task<MethodologyPublicationDiff> PublishWithGraph(IDependencyGraphProvider graph)
    {
        // Публікація й перевірка циклу - у транзакції: підставний uow виконує її тіло.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        Formulas([Formula(1, "M", "CST.A * 2")]);
        return new PublishMethodologyHandler(
                _module, _store, _formulas, _bindings, _units, _uow, _audit, _access, _user, _clock,
                _registries, _keys, _uses, dependencyGraph: graph)
            .HandleAsync(VersionId, "B179", From, CancellationToken.None);
    }

    /// <summary>
    /// Формульна версія, чиї ребра замкнули НОВИЙ цикл залежностей документів, - 422 <c>ECR-TMPL-0422</c> зі шляхом.
    /// </summary>
    /// <remarks>Мутація: прибрати <c>RefuseMethodologiesAsync</c> з формульного шляху <c>PublishMethodologyHandler</c> - червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Directive", "B179")]
    public async Task Формульна_публікація_що_замикає_цикл_документів_відмовляє_зі_шляхом()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => PublishWithGraph(GraphProvider(CycleGraph(writesInto: 30), CycleGraph(writesInto: 10))));

        Assert.Equal("ECR-TMPL-0422", error.ErrorCode);
        Assert.Equal(Ecr.Application.Templates.DependencyCyclePublishCheck.MessageKey, error.Details!["messageKey"]);
        Assert.Equal("HSE301 → HSE400 → HSE301", error.Details["cycle"]);
    }

    /// <summary>Без нового циклу формульна публікація проходить.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Directive", "B179")]
    public async Task Формульна_публікація_без_циклу_проходить()
        => await PublishWithGraph(GraphProvider(CycleGraph(writesInto: 30), CycleGraph(writesInto: 30)));

    /// <summary>
    /// Методологія, що ВЖЕ лежала на циклі (до публікації), не блокується: цикл створила не ця публікація.
    /// </summary>
    /// <remarks>Мутація: передати у <c>RefuseMethodologiesAsync</c> порожній набір замість <c>onCycle</c> - червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Directive", "B179")]
    public async Task Формульна_публікація_методології_що_вже_на_циклі_не_блокується()
        => await PublishWithGraph(GraphProvider(CycleGraph(writesInto: 10), CycleGraph(writesInto: 10)));

    // ─────────────── hse400-direct-ref P2 (AC-14): DOCVALUE перевіряє САМ обробник публікації ───────────────

    private static readonly FakeSourceDocumentValues Sources = new()
    {
        Templates = { new SourceTemplateShape("HSE400", [new SourceTableShape("FG_Internal", ["Density20"])]) },
    };

    private Task<MethodologyPublicationDiff> PublishWithSources()
        => new PublishMethodologyHandler(
                _module, _store, _formulas, _bindings, _units, _uow, _audit, _access, _user, _clock,
                _registries, _keys, _uses, sourceDocuments: Sources)
            .HandleAsync(VersionId, "AC-14", From, CancellationToken.None);

    /// <summary>F333: a methodology does not get the header of the document; the refusal names the field and the way round.</summary>
    /// <remarks>Mutation: remove <c>HeaderReads.Problems</c> from the publication - the version is published.</remarks>
    [Theory]
    [InlineData("HDR.Train * 2")]
    [InlineData("IF(1 = 1, 0, -ROUND(HDR.Train, 2))")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F333")]
    public async Task A_formula_that_reads_the_document_header_is_not_published(string expression)
    {
        Formulas([Formula(1, "M", expression)]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(PublishWithSources);

        Assert.Equal("err.ECR-CALC-0422.publishChecksFailed", error.Details!["messageKey"]);
        Assert.Contains("M: A methodology does not get the document header, so it cannot read \"Train\"", error.Message, StringComparison.Ordinal);
        Assert.False(_version.IsPublished);
    }

    private void Script(string text)
    {
        _version.SetScript(text, Ecr.Scripting.ScriptCompiler.Hash(text));
        _version.SwitchEngine(MethodologyEngine.Script);
    }

    /// <summary>Формула з невідомим шаблоном, таблицею чи рядком — 422 від обробника, версія лишається чернеткою.</summary>
    /// <remarks>Мутація: прибрати виклик <c>RequireValidSourceReferencesAsync</c> з <c>HandleAsync</c> — червоні всі відмови.</remarks>
    [Theory]
    [InlineData("DOCVALUE('HSE401', 'FG_Internal', 'Density20')", "expr.sourceTemplateUnknown")]
    [InlineData("DOCVALUE('HSE400', 'FG_Nope', 'Density20')", "expr.sourceTableUnknown")]
    [InlineData("DOCVALUE('HSE400', 'FG_Internal', 'Nope')", "expr.sourceRowUnknown")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Directive", "hse400-direct-ref")]
    [Trait("Requirement", "hse400-direct-ref-AC-14")]
    public async Task Публікація_формули_з_невідомим_DOCVALUE_відмовляє_422(string expression, string key)
    {
        Formulas([Formula(1, "M", expression)]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(PublishWithSources);

        Assert.Equal(key, error.Details!["messageKey"]);
        Assert.Equal("M", error.Details["formula"]);
        Assert.False(_version.IsPublished);
    }

    /// <summary>Скрипт із невідомим рядком — 422 від обробника ДО перевірок скрипта.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Directive", "hse400-direct-ref")]
    [Trait("Requirement", "hse400-direct-ref-AC-14")]
    public async Task Публікація_скрипта_з_невідомим_DOCVALUE_відмовляє_422()
    {
        Script("rows from T3_00;\noutput A : one = DOCVALUE(\"HSE400\", \"FG_Internal\", \"Nope\");\n");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(PublishWithSources);

        Assert.Equal("expr.sourceRowUnknown", error.Details!["messageKey"]);
        Assert.Equal("script", error.Details["formula"]);
        Assert.False(_version.IsPublished);
    }

    /// <summary>Відоме посилання перевірку проходить: формула публікується, скрипт доходить до своїх перевірок.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Directive", "hse400-direct-ref")]
    [Trait("Requirement", "hse400-direct-ref-AC-14")]
    public async Task Відоме_DOCVALUE_перевірку_проходить()
    {
        Formulas([Formula(1, "M", "DOCVALUE('HSE400', 'FG_Internal', 'Density20') * 2")]);
        await PublishWithSources();
        Assert.True(_version.IsPublished);
    }

    /// <summary>Скрипт із відомим посиланням доходить до перевірок скрипта (їх тут не підключено).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Directive", "hse400-direct-ref")]
    [Trait("Requirement", "hse400-direct-ref-AC-14")]
    public async Task Скрипт_з_відомим_DOCVALUE_перевірку_проходить()
    {
        Script("rows from T3_00;\noutput A : one = DOCVALUE(\"HSE400\", \"FG_Internal\", \"Density20\");\n");
        await Assert.ThrowsAsync<InvalidOperationException>(PublishWithSources);
    }

    // ─────────────────────────────────────────────────────────────────────────

    private Task<MethodologyPublicationDiff> Publish() => PublishWith(null);

    private Task<MethodologyPublicationDiff> PublishWith(IUiStringCatalog? catalog)
        => new PublishMethodologyHandler(
                _module, _store, _formulas, _bindings, _units, _uow, _audit, _access, _user, _clock,
                _registries, _keys, _uses, catalog)
            .HandleAsync(VersionId, "RT-23b", From, CancellationToken.None);

    /// <summary>Формули §5.6; <paramref name="overrides"/> заміняють вираз за кодом.</summary>
    private static List<MethodologyFormula> Hse301(params (string Code, string Expression)[] overrides)
    {
        List<(string Code, string Expression)> formulas =
        [
            ("CASE", "REGFIND('STREAM_CASE', @Stream, @HmbCase)"),
            ("MU", "REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.MOL_PCT * ROW.COMPONENT.MW) / 100"),
            ("S_WT", "CST.M_S * REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.COMPONENT.N_S * ROW.MOL_PCT) / !MU"),
            ("EF_RAW", "CST.M_CO2 * REGSUM('GAS_COMPOSITION', ROW.CASE = !CASE, ROW.COMPONENT.N_C * ROW.MOL_PCT) / 100 / !MU"),
        ];

        foreach (var (code, expression) in overrides)
        {
            var index = formulas.FindIndex(f => f.Code == code);
            if (index >= 0)
            {
                formulas[index] = (code, expression);
            }
            else
            {
                formulas.Add((code, expression));
            }
        }

        return [.. formulas.Select((f, i) => Formula(i + 1, f.Code, f.Expression))];
    }

    /// <summary>
    /// Довідники форми 301 так, як їх віддає БД: описи з полями й первинні ключі
    /// (<c>STREAM_CASE</c>: <c>STREAM + CASE_NAME</c>; <c>GAS_COMPOSITION</c>: <c>CASE + COMPONENT</c>).
    /// </summary>
    private void Registries()
    {
        var stream = Registry("STREAM", Stream, ("NAME", CellDataType.String, null, null));
        var component = Registry(
            "COMPONENT", Component,
            ("MW", CellDataType.Decimal, GramPerMol, null),
            ("N_C", CellDataType.Int, null, null),
            ("N_S", CellDataType.Int, null, null));
        var streamCase = Registry(
            "STREAM_CASE", StreamCase,
            ("STREAM", CellDataType.Lookup, null, Stream),
            ("CASE_NAME", CellDataType.String, null, null),
            ("T_C", CellDataType.Decimal, Kilogram, null));
        var composition = Registry(
            "GAS_COMPOSITION", GasComposition,
            ("CASE", CellDataType.Lookup, null, StreamCase),
            ("COMPONENT", CellDataType.Lookup, null, Component),
            ("MOL_PCT", CellDataType.Decimal, null, null));

        _registries.ListDefinitionsAsync(Arg.Any<CancellationToken>())
                   .Returns(new List<RegistryDef> { stream, component, streamCase, composition });

        _keys.ListActiveKeysAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns(new List<RegistryKeyDef>());
        _keys.ListActiveKeysAsync(StreamCase, Arg.Any<CancellationToken>())
             .Returns(new List<RegistryKeyDef> { PrimaryKey(streamCase, "STREAM", "CASE_NAME") });
        _keys.ListActiveKeysAsync(GasComposition, Arg.Any<CancellationToken>())
             .Returns(new List<RegistryKeyDef> { PrimaryKey(composition, "CASE", "COMPONENT") });
    }

    private static RegistryDef Registry(
        string code, int id, params (string Code, CellDataType Type, int? Unit, int? Target)[] fields)
    {
        var registry = new RegistryDef(EcrCode.Create(code), Text(code), isTemporal: false);
        SetId(registry, id);

        var ordinal = 0;
        foreach (var (fieldCode, type, unit, target) in fields)
        {
            ordinal++;
            var field = new RegistryFieldDef(id, EcrCode.Create(fieldCode), Text(fieldCode), type, ordinal);
            SetId(field, (id * 10) + ordinal);
            field.Update(Text(fieldCode), ordinal, isRequired: true);
            field.MeasureIn(unit);
            field.PointTo(target);
            registry.AddField(field);
        }

        return registry;
    }

    private static RegistryKeyDef PrimaryKey(RegistryDef registry, params string[] fieldCodes)
    {
        var key = new RegistryKeyDef(
            registry.Id,
            EcrCode.Create("PK"),
            Text("PK"),
            [.. fieldCodes.Select(c => registry.Fields.Single(f => f.Code == c))],
            isPrimary: true,
            ignoreCase: true,
            Author,
            Now);
        SetId(key, registry.Id * 100);
        return key;
    }

    private static UnitCatalogSnapshot Catalogue()
        => new(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
            {
                ["t"] = new(Tonne, "t", Mass, 1000m),
                ["kg"] = new(Kilogram, "kg", Mass),
                ["g/mol"] = new(GramPerMol, "g/mol", 4),
            },
            new Dictionary<string, int>(StringComparer.Ordinal));

    private void Formulas(List<MethodologyFormula> formulas)
        => _store.GetFormulasAsync(VersionId, Arg.Any<CancellationToken>()).Returns(formulas);

    private static MethodologyFormula Formula(int id, string code, string expression)
    {
        var formula = new MethodologyFormula(VersionId, EcrCode.Create(code), expression);
        formula.SetScope(MethodologyFormulaScope.Row);
        SetId(formula, id);
        return formula;
    }

    private static void SetId(Entity<int> entity, int id)
        => typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(entity, id);

    private static AccessProfile Profile(bool seesRegistries = true) => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p",
        UserId = Reviewer,
        SecurityStamp = "s",
        Permissions = seesRegistries
            ? new HashSet<string>(StringComparer.Ordinal) { "Calculation.Publish", "Registry.View" }
            : new HashSet<string>(StringComparer.Ordinal) { "Calculation.Publish" },
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(),
        RoleIds = new HashSet<int>(),
    };

    private static List<MethodologyTestCase> TestCases() =>
    [
        new("golden-rt23b",
            new CalculationInput(
                new MethodologyDescriptor(
                    OwnerId, VersionId, "HSE301", "1.0.0", CalculationLevel.Configuration,
                    NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off),
                DocumentId: 700,
                TableInstanceId: 500,
                PeriodKey: new PeriodKey(202601),
                SourceRowKey: "E-1",
                Arguments: []),
            new Dictionary<string, decimal> { ["tons"] = 1m },
            Tolerance: 0.000001m),
    ];

    private static CalculationOutput Output(CalculationInput input) =>
        new(input.DocumentId, input.SourceRowKey,
            [new CalculationOutputValue(input.Methodology.MethodologyVersionId, null, "tons", 1m, Tonne)],
            []);

    private static LocalizedText Text(string value)
        => new(new Dictionary<string, string> { ["en"] = value });
}
