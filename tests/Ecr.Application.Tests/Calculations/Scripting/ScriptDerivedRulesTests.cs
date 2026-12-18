using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Documents.RequiredInputs;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.Scripting;

/// <summary>
/// ✎ integ-ms-script-rules (рішення людини 18.12, варіант A): правила рядків, виведені з умов <c>where</c> версії-скрипта, —
/// у формі формульних правил (MatchJson за Id колонок, текст умови для людини), а умова, якої рівності не виражають, —
/// жодного правила і чесний текст «не розпізнано».
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально): (1) у <c>ScriptDerivedRules.BuildAsync</c> не повертати Fail для нерозпізнаної умови (продовжити з
/// порожніми термами) — червоні «нерівність» і «частково»; (2) <c>{}</c> не в кінці (Prepend замість Concat) — червоний
/// «усі рядки останнім»; (3) <c>DerivedSeverity</c> без гілки <c>conditional</c> — червоний «гілка — Warn».
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "integ-ms-script-rules")]
public sealed class ScriptDerivedRulesTests
{
    private static readonly LiveTable T1 = ScriptTestKit.Table(
        "T1", [ScriptTestKit.Column(11, "KIND", CellDataType.String), ScriptTestKit.Column(12, "FUEL", CellDataType.String), ScriptTestKit.Column(13, "A")]);

    private static readonly LiveTable T2 = ScriptTestKit.Table(
        "T2", [ScriptTestKit.Column(21, "K2", CellDataType.String), ScriptTestKit.Column(22, "A")], tableId: 200);

    private static Task<long?> Entry(string registry, string entry, CancellationToken ct)
        => Task.FromResult<long?>(registry == "FUELS" && entry == "DIESEL" ? 77 : null);

    private static Task<ScriptDerivedRuleSet> Derive(string text, params LiveTable[] tables)
        => ScriptDerivedRules.BuildAsync(5, ScriptTestKit.Compile(text).Script!, tables, Entry, default);

    [Fact]
    public async Task Рівність_дає_одне_правило_з_Id_колонки_і_текстом_умови()
    {
        var set = await Derive("rows from T1 where row.KIND == \"Gas\"; output O1 : t = row.A * 2;", T1);

        Assert.Null(set.Unrecognized);
        var rule = Assert.Single(set.Rules);
        Assert.Equal("{\"11\":\"Gas\"}", rule.MatchJson);
        Assert.Equal("row.KIND == \"Gas\"", rule.ConditionText);
        Assert.Equal("row.KIND == \"Gas\"", rule.DisplayCode);
        Assert.True(rule.IsDerived);
        Assert.StartsWith(MethodologyRule.DerivedCodePrefix, rule.Code, StringComparison.Ordinal);
        Assert.Equal(5, rule.MethodologyVersionId);
    }

    [Fact]
    public async Task In_і_або_дають_по_правилу_на_диз_юнкт_а_запис_довідника_Id()
    {
        var set = await Derive(
            "rows from T1 where row.KIND in (\"Gas\", \"Oil\") && row.FUEL == entry(\"FUELS\", \"DIESEL\") || row.FUEL == \"Coal\";\n"
            + "output O1 : t = row.A;",
            T1);

        Assert.Null(set.Unrecognized);
        Assert.Equal(
            ["{\"11\":\"Gas\",\"12\":\"77\"}", "{\"11\":\"Oil\",\"12\":\"77\"}", "{\"12\":\"Coal\"}"],
            set.Rules.Select(r => r.MatchJson).Order(StringComparer.Ordinal));
        Assert.Equal([1, 2, 3], set.Rules.Select(r => r.Priority));
        Assert.Equal(3, set.Rules.Select(r => r.Code).Distinct().Count());
    }

    [Fact]
    public async Task Запис_довідника_якого_немає_не_збігається_ні_з_чим()
    {
        var set = await Derive(
            "rows from T1 where row.FUEL == entry(\"FUELS\", \"NOPE\") || row.KIND == \"Gas\"; output O1 : t = row.A;", T1);

        Assert.Equal(["{\"11\":\"Gas\"}"], set.Rules.Select(r => r.MatchJson));
    }

    [Fact]
    public async Task Таблиця_без_умови_всі_рядки_останнім()
    {
        var set = await Derive("rows from T1 where row.KIND == \"Gas\"; rows from T2; output O1 : t = row.A;", T1, T2);

        Assert.Equal(["{\"11\":\"Gas\"}", "{}"], set.Rules.Select(r => r.MatchJson));
        Assert.Equal("rows from T2", set.Rules[^1].ConditionText);
    }

    [Theory]
    [InlineData("rows from T1 where row.KIND != \"Gas\"; output O1 : t = row.A;")]
    [InlineData("rows from T1 where !(row.KIND == \"Gas\"); output O1 : t = row.A;")]
    [InlineData("rows from T1 where row.KIND == null; output O1 : t = row.A;")]
    public async Task Нерівність_не_дає_правил_і_каже_текст_умови(string text)
    {
        var set = await Derive(text, T1);

        Assert.Empty(set.Rules);
        Assert.NotNull(set.Unrecognized);
        Assert.Contains("KIND", set.Unrecognized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Частково_розпізнана_версія_не_отримує_жодного_правила()
    {
        var set = await Derive(
            "rows from T1 where row.KIND == \"Gas\"; rows from T2 where row.K2 != \"x\"; output O1 : t = row.A;", T1, T2);

        Assert.Empty(set.Rules);
        Assert.Contains("K2", set.Unrecognized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Невідома_таблиця_чи_колонка_не_дає_правил()
    {
        Assert.Empty((await Derive("rows from T1 where row.KIND == \"Gas\"; output O1 : t = row.A;", T2)).Rules);
        var noColumn = ScriptTestKit.Table("T1", [ScriptTestKit.Column(13, "A")]);
        var set = await Derive("rows from T1 where row.KIND == \"Gas\"; output O1 : t = row.A;", noColumn);
        Assert.Empty(set.Rules);
        Assert.NotNull(set.Unrecognized);
    }

    [Fact]
    public async Task Матеріалізатор_пише_виведені_правила_і_текст_нерозпізнаної_умови()
    {
        var store = ScriptTestKit.Store();
        store.ReplaceDerivedRulesAsync(default, default!, default, default).ReturnsForAnyArgs(true);
        var materializer = new ScriptMaterializer(
            store, Substitute.For<IMethodologyDraftStore>(), ScriptTestKit.Catalog(), Substitute.For<ICalculationBindingStore>());

        var count = await materializer.ReplaceDerivedRulesAsync(
            50, ScriptTestKit.Compile("rows from T1 where row.KIND == \"Gas\"; output O1 : t = row.A;").Script!, [T1], default);
        await materializer.ReplaceDerivedRulesAsync(
            51, ScriptTestKit.Compile("rows from T1 where row.KIND != \"Gas\"; output O1 : t = row.A;").Script!, [T1], default);

        Assert.Equal(1, count);
        await store.Received(1).ReplaceDerivedRulesAsync(
            50, Arg.Is<IReadOnlyList<MethodologyRule>>(r => r.Count == 1), null, Arg.Any<CancellationToken>());
        await store.Received(1).ReplaceDerivedRulesAsync(
            51, Arg.Is<IReadOnlyList<MethodologyRule>>(r => r.Count == 0), Arg.Is<string?>(t => t != null && t.Contains("!=")), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false, false, RequiredInputSeverity.Block)]
    [InlineData(false, false, true, RequiredInputSeverity.Warn)]
    [InlineData(true, false, false, RequiredInputSeverity.Warn)]
    [InlineData(false, true, false, RequiredInputSeverity.Warn)]
    public void Виведена_вимога_Block_лише_для_поля_на_кожному_шляху_версії_з_правилами(
        bool scriptWithoutRules, bool monthResolved, bool conditional, RequiredInputSeverity expected)
        => Assert.Equal(expected, MethodologyRequiredInputs.DerivedSeverity(scriptWithoutRules, monthResolved, conditional));

    [Fact]
    public void Поле_в_гілці_чи_необов_язкове_позначається_умовним()
    {
        var script = ScriptTestKit.Compile(
            "rows from T1; var b = row.KIND == \"Gas\" ? row.FUEL : \"x\"; output O1 : t = row.A + row.B? * 0; output O2 : t = b;").Script!;

        var fields = ScriptReadFields.Of(script).ToDictionary(f => f.FieldCode, f => f.IsConditional, StringComparer.OrdinalIgnoreCase);

        Assert.False(fields["A"]);
        Assert.False(fields["KIND"]);
        Assert.True(fields["FUEL"]);
        Assert.True(fields["B"]);
    }
}
