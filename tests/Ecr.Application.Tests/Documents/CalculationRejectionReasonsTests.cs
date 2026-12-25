// tests/Ecr.Application.Tests/Documents/CalculationRejectionReasonsTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ 10.11 (doc 95, P1-V9-0093): рядок T3_00 закрило правило методології, але правило категорії
/// (<c>!ECW_Location = !ECW_RepairStatus + '_' + !ECW_Category</c>) не дало ключа — порожня «Overhauled engines».
/// Панель казала «none» без причини. Тепер <c>GET …/calculation-issues</c> для проблеми <c>CategoryRuleRejected</c>
/// називає правило, що закрило рядок, і колонку, яку треба заповнити (редаговану, а не обчислювану з неї).
/// </summary>
/// <remarks>
/// Мутації: не мапити обчислювану колонку на джерело її формули — червоніє перший тест (назветься «Overhauled»);
/// прибрати перевірку <c>canReadColumn</c> — червоніє «прихована колонка».
/// </remarks>
public sealed class CalculationRejectionReasonsTests
{
    private const long Document = 95;
    private const int Period = 202610;
    private const int MethodologyId = 2;
    private const long Instance = 55527;
    private const long RowId = 667208;
    private const string RowKey = "2ac8045fc3d5422089751775b45be468";
    private static readonly DateTime Now = new(2026, 11, 10, 16, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Відхилений_рядок_називає_правило_і_порожню_редаговану_колонку()
    {
        var result = await new World().Handler().HandleAsync(Document, Period, null, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal(ICalculationIssueStore.CategoryRuleRejected, item.Kind);
        Assert.Equal("R_C05_01_01", item.RuleCode);
        var column = Assert.Single(item.Columns!);
        Assert.Equal("Land_OverhauledEnginesRef", column.Code);
        Assert.Null(item.CurrentValues);
        Assert.Null(result.Tables);
    }

    /// <summary>The empty input is named, not the column that a formula of the row computes from it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "row-formula-readers")]
    public async Task A_rejected_row_names_the_empty_input_of_the_formula_of_the_row()
    {
        var result = await new World { FormulaOfRow = true }.Handler().HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.Equal(["Land_OverhauledEnginesRef"], Assert.Single(result.Items).Columns!.Select(c => c.Code));
    }

    /// <summary>
    /// ✎ integ-ms-script-rules: правило, виведене з умови <c>where</c> скрипта, людині називається текстом умови, а не
    /// службовим кодом SCRIPT_n. МУТАЦІЯ (локально): <c>Displayed</c> повертає предикати без заміни — червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "integ-ms-script-rules")]
    public async Task Виведене_правило_називається_текстом_умови()
    {
        var result = await new World { DerivedRule = true }.Handler().HandleAsync(Document, Period, null, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal("row.Land_TypeFuel == \"36\"", item.RuleCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Прихована_колонка_не_називається_а_правило_лишається()
    {
        var result = await new World { HideRef = true }.Handler().HandleAsync(Document, Period, null, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal("R_C05_01_01", item.RuleCode);
        Assert.Null(item.Columns);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Заповнена_колонка_не_називається()
    {
        var result = await new World { RefFilled = true }.Handler().HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.Null(Assert.Single(result.Items).Columns);
    }

    /// <summary>
    /// ⚡ 10.11 (людина: «продуктивність на великих навантаженнях»): 450 відхилених рядків однієї таблиці — комірки
    /// читаються пачками по <c>ReadChunkRows</c> рядків (3 звернення), а не по зверненню на рядок (450).
    /// Мутація: читати комірки в циклі по проблемі (як було) — 450 викликів, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Комірки_відхилених_рядків_читаються_пачками_а_не_по_рядку()
    {
        var world = new World { Rows = 450 };

        var result = await world.Handler().HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.Equal(450, result.Items.Count);
        Assert.All(result.Items, i => Assert.Equal("R_C05_01_01", i.RuleCode));
        Assert.All(result.Items, i => Assert.Equal("Land_OverhauledEnginesRef", Assert.Single(i.Columns!).Code));
        await world.Cells.Received(3).ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ⚡ b29 issues-year-perf: комірки відхилених рядків ВСІХ таблиць періоду — одним пакетним зверненням (було: по зверненню на
    /// таблицю; на doc 96 — 23 таблиці × 12 місяців). Результат кожної таблиці той самий, що й без сусідніх.
    /// Мутація: читати в циклі по таблицях (як було) — 3 виклики замість 1, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Комірки_таблиць_періоду_читаються_одним_зверненням_а_результат_таблиці_той_самий()
    {
        var world = new World { Tables = 3, Rows = 2 };

        var result = await world.Handler().HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.Equal(6, result.Items.Count);
        var first = result.Items.Where(i => i.TableCode == "T3_00").ToList();
        Assert.Equal(2, first.Count);
        Assert.All(first, i => Assert.Equal("R_C05_01_01", i.RuleCode));
        Assert.All(first, i => Assert.Equal("Land_OverhauledEnginesRef", Assert.Single(i.Columns!).Code));
        await world.Cells.Received(1).ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// AN-164 (doc 96, LTD-A41): рядок, закритий правилом, але без входів формул (<c>MissingInputs</c>), називає правило
    /// й порожні колонки, які читають УСІ формули версії, — і ті, яких правило категорії не згадує (<c>Land_Consumption</c>).
    /// Мутація: для <c>MissingInputs</c> брати аргументи лише правила категорії — <c>Land_Consumption</c> не названо, тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядок_без_входів_називає_правило_і_порожні_колонки_всіх_формул()
    {
        var result = await new World { Kind = ICalculationIssueStore.MissingInputs }.Handler()
            .HandleAsync(Document, Period, null, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal(ICalculationIssueStore.MissingInputs, item.Kind);
        Assert.Equal("R_C05_01_01", item.RuleCode);
        Assert.Equal(["Land_OverhauledEnginesRef", "Land_Consumption"], item.Columns!.Select(c => c.Code));
        Assert.Null(item.CurrentValues);
        Assert.Null(result.Tables);
    }

    /// <summary>
    /// ⚡ b30 issues-speed: відповідь «за рік» читає правила версій ОДНИМ зверненням на всі версії (було: поштучно на кожну пару
    /// «версія × версія шаблону» — doc 96, 33 пари у першому місяці = ~100 звернень), а причини ті самі, що й поштучно.
    /// Мутація: <c>PrimeRulesAsync</c> не кликати — <c>GetRulesAsync</c> викликається поштучно, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "b30-issues-speed")]
    public async Task Відповідь_за_рік_читає_правила_версій_одним_зверненням_і_причини_ті_самі()
    {
        var world = new World { Tables = 2, Rows = 2 };
        var single = await world.Handler().HandleAsync(Document, Period, null, CancellationToken.None);
        var rules = await world.MethodologySub.GetRulesAsync(2, CancellationToken.None);
        world.MethodologySub.GetRulesOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(rules);
        world.MethodologySub.ClearReceivedCalls();

        var reasons = new CalculationRejectionReasons(
            world.RowStoreSub, world.Cells, world.MetadataSub, world.PeriodSub, world.MethodologySub, new RealFormulaEngine(), null);
        var cache = new CalculationReasonsReadCache { PrefetchPeriodRows = true };
        var year = await reasons.BuildAsync(
            Document, new PeriodKey(Period), null, world.IssueRows, _ => true, (_, _) => true, CancellationToken.None, cache);

        Assert.Equal(world.IssueRows.Count, year.Count);
        Assert.Contains(year.Values, r => r.RuleCode == "R_C05_01_01");
        foreach (var item in single.Items)
        {
            var row = world.IssueRows.Single(r => r.TableCode == item.TableCode && r.RowKey == item.RowKey);
            Assert.Equal(item.RuleCode, year[(row.TableDefId, row.RowKey, row.MethodologyId)].RuleCode);
        }

        await world.MethodologySub.Received(1).GetRulesOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        await world.MethodologySub.DidNotReceiveWithAnyArgs().GetRulesAsync(default, default);
    }

    /// <summary>
    /// ⚡ b30 issues-speed: у відповіді «за рік» екземпляри, ключі рядків і опубліковані версії одного періоду читаються раз на
    /// всю відповідь (раніше — для причин місяця й ще раз для пакета власника того ж місяця). Мутація: прибрати кеш у
    /// <c>TableInstancesOfPeriodAsync</c>/<c>RowIdsBatchAsync</c>/<c>PublishedVersionsOfAsync</c> — лічильники 2 замість 1.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "b30-issues-speed")]
    public async Task Відповідь_за_рік_читає_екземпляри_рядки_і_версії_періоду_раз_на_відповідь()
    {
        var world = new World();
        _ = world.Handler();
        var reasons = new CalculationRejectionReasons(
            world.RowStoreSub, world.Cells, world.MetadataSub, world.PeriodSub, world.MethodologySub, new RealFormulaEngine(), null);
        var cache = new CalculationReasonsReadCache { PrefetchPeriodRows = true };

        for (var round = 0; round < 3; round++)
        {
            _ = await reasons.BuildAsync(
                Document, new PeriodKey(Period), null, world.IssueRows, _ => true, (_, _) => true, CancellationToken.None, cache);
        }

        await world.RowStoreSub.Received(1).GetTableInstancesAsync(Document, new PeriodKey(Period), Arg.Any<CancellationToken>());
        await world.RowStoreSub.Received(1).GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), new PeriodKey(Period), Arg.Any<CancellationToken>());
        await world.MethodologySub.Received(1).GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
    }

    private sealed class World
    {
        public string Kind { get; init; } = ICalculationIssueStore.CategoryRuleRejected;

        public bool HideRef { get; init; }

        /// <summary>The computed column is written by a formula of the row; the inputs are of a type that such a formula never writes.</summary>
        public bool FormulaOfRow { get; init; }

        public bool DerivedRule { get; init; }

        public bool RefFilled { get; init; }

        /// <summary>Скільки відхилених рядків у таблиці (перший — <see cref="RowKey"/>/<see cref="RowId"/>).</summary>
        public int Rows { get; init; } = 1;

        /// <summary>✎ b29: скільки таблиць у періоді (перша — з правилами; решта — лише з відхиленими рядками).</summary>
        public int Tables { get; init; } = 1;

        public ICellStore Cells { get; } = Substitute.For<ICellStore>();

        /// <summary>✎ b30: сховища, з яких зібрано <see cref="Handler"/> (для тестів, що будують причини напряму).</summary>
        public IRowStore RowStoreSub { get; } = Substitute.For<IRowStore>();

        public IMethodologyStore MethodologySub { get; } = Substitute.For<IMethodologyStore>();

        public IPeriodStore PeriodSub { get; } = Substitute.For<IPeriodStore>();

        public IMetadataCache MetadataSub { get; } = Substitute.For<IMetadataCache>();

        public IReadOnlyList<CalculationIssueRow> IssueRows { get; private set; } = [];

        private string KeyOf(int i) => i == 0 ? RowKey : $"k{i}";

        private long IdOf(int i) => RowId + i;

        public GetCalculationIssuesHandler Handler()
        {
            var template = new TemplateBuilder { TemplateVersionId = 9 };
            var sheet = template.Sheet("S03_STATIONARY_EQUIPMENT");
            var table = template.Table(sheet, "T3_00", FormulaOfRow ? TableRowMode.Fixed : TableRowMode.Dynamic, TableLayoutKind.PerPeriodInstance);
            var inputType = FormulaOfRow ? CellDataType.Lookup : CellDataType.String;
            var status = template.Column(table, "Land_Status", inputType);
            var fuel = template.Column(table, "Land_TypeFuel", inputType);
            var power = template.Column(table, "Land_Power");
            var overhauledRef = template.Column(table, "Land_OverhauledEnginesRef", inputType);
            var overhauled = template.Column(table, "Land_OverhauledEngines", CellDataType.String);
            const string NameOfRef = "REGFIELD([Land_OverhauledEnginesRef], 'NAME')";
            _ = FormulaOfRow
                ? template.Formula(table, NameOfRef, FormulaScope.Row, row: template.Row(table, RowKey))
                : template.Formula(table, NameOfRef, column: overhauled);
            _ = template.Column(table, "Land_Consumption");
            var extra = Enumerable.Range(1, Tables - 1).Select(n =>
            {
                var more = template.Table(sheet, $"T3_0{n}", TableRowMode.Dynamic, TableLayoutKind.PerPeriodInstance);
                return (Table: more, Status: template.Column(more, "Land_Status", CellDataType.String),
                    Fuel: template.Column(more, "Land_TypeFuel", CellDataType.String));
            }).ToList();
            var snapshot = template.Build();

            var builder = new AccessBuilder { UserId = 9 }
                .Permission(GetCalculationIssuesHandler.Permission)
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
            if (HideRef)
            {
                builder.Deny(ResourceKind.Column, overhauledRef.Id);
            }

            var access = Substitute.For<IAccessDecisionService>();
            access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
            access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
                  .Returns(EditDecision.Allow());
            access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
                  .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));

            var issues = Substitute.For<ICalculationIssueStore>();
            IssueRows = [
                .. Enumerable.Range(0, Rows).Select(i => new CalculationIssueRow(
                    table.Id, "T3_00", null, i + 1, KeyOf(i), Kind, "ECW_C05_01", Now,
                    MethodologyId)),
                .. extra.SelectMany(e => Enumerable.Range(0, Rows).Select(i => new CalculationIssueRow(
                    e.Table.Id, "T3_0X", null, i + 1, KeyOf(i), Kind, "ECW_C05_01", Now, MethodologyId))),
            ];
            issues.ListAsync(Document, Period, null, Arg.Any<CancellationToken>()).Returns(IssueRows);

            var user = Substitute.For<ICurrentUser>();
            user.UserId.Returns(9);

            var version = new MethodologyVersion(MethodologyId, "V1", CalculationLevel.Configuration, 1, Now);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(version, 2);
            var rules = new List<MethodologyRule>
            {
                version.AddRule(EcrCode.Create("R_C05_01_02"), $$"""{"{{fuel.Id}}":"38","{{status.Id}}":"1"}""", 20),
                DerivedRule
                    ? MethodologyRule.Derived(2, 1, $$"""{"{{fuel.Id}}":"36","{{status.Id}}":"1"}""", "row.Land_TypeFuel == \"36\"")
                    : version.AddRule(EcrCode.Create("R_C05_01_01"), $$"""{"{{fuel.Id}}":"36","{{status.Id}}":"1"}""", 10),
            };
            var formulas = new List<MethodologyFormula>
            {
                version.AddFormula(EcrCode.Create("ECW_Location"), "!ECW_RepairStatus + '_' + !ECW_Category", FormulaResultType.Text, null),
                version.AddFormula(
                    EcrCode.Create("ECW_RepairStatus"),
                    "if(@Land_OverhauledEngines = 'Not passed overhaul', 'Loc_BeforeMR', '')", FormulaResultType.Text, null),
                version.AddFormula(EcrCode.Create("ECW_Category"), "if(@Land_Power < 73.6, 'A', 'B')", FormulaResultType.Text, null),
                version.AddFormula(EcrCode.Create("ECW_Tons"), "@Land_Consumption? * CST.K", FormulaResultType.Number, null),
            };
            version.Publish(publishedByUserId: 2, "тест", new DateOnly(2024, 1, 1), testsPassed: true, Now);

            var methodologies = MethodologySub;
            methodologies.GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                         .Returns([version]);
            methodologies.GetRulesAsync(2, Arg.Any<CancellationToken>()).Returns(rules);
            methodologies.GetFormulasAsync(2, Arg.Any<CancellationToken>()).Returns(formulas);
            methodologies.GetCategoryRuleAsync(2, Arg.Any<CancellationToken>()).Returns("!ECW_Location");
            methodologies.GetLibraryContentsAsync(2, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                         .Returns(Array.Empty<MethodologyLibraryContent>());

            var periods = PeriodSub;
            periods.FindPeriodBoundsAsync(Document, Period, Arg.Any<CancellationToken>())
                   .Returns(new PeriodBounds(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31)));

            var rowIdMap = new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [Instance] = Enumerable.Range(0, Rows).ToDictionary(KeyOf, IdOf),
            };
            foreach (var (_, n) in extra.Select((e, n) => (e, n)))
            {
                rowIdMap[Instance + 1 + n] = Enumerable.Range(0, Rows).ToDictionary(KeyOf, i => IdOf(i) + (1_000_000L * (n + 1)));
            }

            var rowStore = RowStoreSub;
            rowStore.GetTableInstancesAsync(Document, new PeriodKey(Period), Arg.Any<CancellationToken>())
                    .Returns([
                        new TableInstanceRef(Instance, Document, table.Id, 9, Period),
                        .. extra.Select((e, n) => new TableInstanceRef(Instance + 1 + n, Document, e.Table.Id, 9, Period)),
                    ]);
            rowStore.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), new PeriodKey(Period), Arg.Any<CancellationToken>())
                    .Returns(rowIdMap);

            var key = new PeriodKey(Period);
            var values = new Dictionary<CellAddress, CellValueData>();
            for (var i = 0; i < Rows; i++)
            {
                values[new CellAddress(key, IdOf(i), status.Id)] = new() { ValueString = "1" };
                values[new CellAddress(key, IdOf(i), fuel.Id)] = new() { ValueString = "36" };
                values[new CellAddress(key, IdOf(i), power.Id)] = new() { ValueNumeric = 22m };
                if (RefFilled)
                {
                    values[new CellAddress(key, IdOf(i), overhauledRef.Id)] = new() { ValueString = "48" };
                }
            }

            foreach (var (e, n) in extra.Select((e, n) => (e, n)))
            {
                for (var i = 0; i < Rows; i++)
                {
                    values[new CellAddress(key, IdOf(i) + (1_000_000L * (n + 1)), e.Status.Id)] = new() { ValueString = "1" };
                    values[new CellAddress(key, IdOf(i) + (1_000_000L * (n + 1)), e.Fuel.Id)] = new() { ValueString = "36" };
                }
            }

            var cells = Cells;
            cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
                 .Returns(call => (IReadOnlyDictionary<CellAddress, CellValueData>)call.Arg<IReadOnlyCollection<CellAddress>>()
                     .Where(values.ContainsKey).ToDictionary(a => a, a => values[a]));

            var metadata = MetadataSub;
            metadata.GetAsync(9, Arg.Any<CancellationToken>()).Returns(snapshot);

            return new GetCalculationIssuesHandler(
                issues, access, user, rowStore, cells, metadata, periods, methodologies,
                columnMapper: null, formulaEngine: new RealFormulaEngine());
        }
    }
}
