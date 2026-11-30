// tests/Ecr.Application.Tests/Recalculation/SourceDocumentValueRecalculationTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Recalculation;

/// <summary>
/// ✎ hse400-direct-ref P1 (людина 30.11: «ми маємо брати на пряму з документу!!»): <c>DOCVALUE</c> у формулі колонки Land
/// через справжній <see cref="RecalculationService"/> — документ HSE400 ПРОЄКТУ документа, що рахується (AC-1, AC-5, AC-6),
/// без HSE400 у проєкті — «немає даних» (AC-4), нередагований рядок перераховується після зміни HSE400 (AC-9).
/// </summary>
/// <remarks>
/// Мутаційні докази (AC-13, лише ці тести): (1) у <c>RowLocalFormulaClassifier.IsLocalFunction</c> прибрати гілку
/// <c>DOCVALUE</c> — червоніє <see cref="PATCH_комірки_Land_перераховує_і_нередагований_рядок_після_зміни_HSE400"/> (R2 лишається
/// старим) і теорія класифікатора; (2) у <c>RecalculationService</c> не передати <c>SourceDocuments</c> у контекст — червоніють
/// усі тести з числами.
/// </remarks>
public sealed class SourceDocumentValueRecalculationTests
{
    private const long MainInstance = 500;
    private const int Version = 1;
    private const long FirstRowId = 1001;
    private const string Formula = "DOCVALUE('HSE400', [Stream], 'Density20') * [C1]";

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();
    private readonly IDocumentHeaderStore _headers = Substitute.For<IDocumentHeaderStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();

    private readonly FakeSourceDocumentValues _sources = new FakeSourceDocumentValues()
        .Document(700, projectId: 1)
        .Document(701, projectId: 2)
        .Document(702, projectId: 3)
        .Value(1, "HSE400", 2026, 1, "FG_Internal", "Density20", 0.81m)
        .Value(1, "HSE400", 2026, 1, "LPG_HMB", "Density20", 1.9m)
        .Value(2, "HSE400", 2027, 1, "FG_Internal", "Density20", 0.71m)
        .Value(2, "HSE400", 2027, 1, "LPG_HMB", "Density20", 1.7m)

        // Чужий проєкт і чужий рік — пастки: їх не має взяти жоден документ проєкту 1 чи 2.
        .Value(2, "HSE400", 2026, 1, "FG_Internal", "Density20", 99m)
        .Value(1, "HSE400", 2027, 1, "FG_Internal", "Density20", 98m);

    private int _streamId;
    private int _c1Id;
    private int _resultId;
    private FormulaDef _formula = null!;

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "hse400-direct-ref-AC-9")]
    [InlineData("DOCVALUE('HSE400', [Stream], 'Density20')")]
    [InlineData("DOCVALUE('HSE400', 'FG_Internal', 'Density20') * [C1]")]
    public void DOCVALUE_не_рядково_локальна_навіть_з_літералами(string expression)
    {
        var formula = new FormulaDef(1, FormulaScope.Column, expression, ExpressionDialect.Template);
        var parsed = new RealFormulaEngine().Parse(expression, ExpressionDialect.Template);

        Assert.True(parsed.IsSuccess);
        Assert.False(RowLocalFormulaClassifier.IsRowLocal(formula, parsed.Expression!.Root));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "hse400-direct-ref-AC-5")]
    public async Task Той_самий_шаблон_у_проєктах_2026_і_2027_бере_кожен_свій_HSE400()
    {
        // Одна версія шаблону, одна формула — два документи різних проєктів і років.
        Arrange(documentId: 700, period: 202601);
        var written2026 = await Service().RecalculateAllAsync(700, new PeriodKey(202601), CancellationToken.None);

        Assert.Equal(2, written2026);
        Assert.Equal([0.81m, 3.8m], Results());

        _cells.ClearReceivedCalls();
        Arrange(documentId: 701, period: 202701);
        var written2027 = await Service().RecalculateAllAsync(701, new PeriodKey(202701), CancellationToken.None);

        Assert.Equal(2, written2027);
        Assert.Equal([0.71m, 3.4m], Results());

        // Один запит на прогін — проєкт і рік документа прогону; чужого проєкту ніхто не питав.
        Assert.Equal([(1, "HSE400", 2026), (2, "HSE400", 2027)], _sources.Reads);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "hse400-direct-ref-AC-9")]
    public async Task PATCH_комірки_Land_перераховує_і_нередагований_рядок_після_зміни_HSE400()
    {
        Arrange(documentId: 700, period: 202601);

        // HSE400 проєкту змінено (LPG_HMB 1.9 → 2.5); користувач правит лише R1.C1.
        _sources.Value(1, "HSE400", 2026, 1, "LPG_HMB", "Density20", 2.5m);
        var dirty = new DirtySet();
        dirty.Add(new CellAddress(new PeriodKey(202601), FirstRowId, _c1Id));

        var written = await Service().RecalculateAsync(MainInstance, dirty, CancellationToken.None);

        // R2 (нередагований) — 2.5 · 2 = 5, а не застарілий 0.
        Assert.Equal(2, written);
        Assert.Equal([0.81m, 5m], Results());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "hse400-direct-ref-AC-4")]
    public async Task Проєкт_без_HSE400_не_бере_чужого_документа_і_не_пише_чисел()
    {
        // Проєкт 3 HSE400 не має, а в проєктах 1 і 2 за 2026 рік він є.
        Arrange(documentId: 702, period: 202601);

        await Service().RecalculateAllAsync(702, new PeriodKey(202601), CancellationToken.None);

        // «Немає даних»: застарілі числа знято, жодного числа (зокрема 99 проєкту 2) не записано.
        Assert.All(ResultUpserts(), u => Assert.Null(u.Value.ValueNumeric));
        Assert.Equal([(3, "HSE400", 2026)], _sources.Reads);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "hse400-direct-ref-AC-10")]
    public async Task Без_читача_джерел_DOCVALUE_порожній_а_не_число()
    {
        Arrange(documentId: 700, period: 202601);

        await Service(withSources: false).RecalculateAllAsync(700, new PeriodKey(202601), CancellationToken.None);

        Assert.All(ResultUpserts(), u => Assert.Null(u.Value.ValueNumeric));
    }

    private decimal[] Results() => [.. ResultUpserts().Select(u => u.Value.ValueNumeric!.Value)];

    private List<CellRecord> ResultUpserts()
        => [.. _cells.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICellStore.ApplyBatchAsync))
            .SelectMany(c => (IReadOnlyCollection<CellChangeSet>)c.GetArguments()[0]!)
            .SelectMany(set => set.Upserts)
            .Where(u => u.Address.ColumnDefId == _resultId)
            .OrderBy(u => u.Address.TableRowId)];

    private RecalculationService Service(bool withSources = true)
    {
        _units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        _headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        return new(
            _cells, _rows, _periods, _metadata, _versions, new RealFormulaEngine(), _units,
            Substitute.For<IRegistryStore>(), _headers, Substitute.For<IAuditWriter>(),
            new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            _uow, Substitute.For<ISheetEditGate>(),
            sourceDocuments: withSources ? _sources : null);
    }

    /// <summary>
    /// Таблиця Land: <c>Stream</c>, <c>C1</c> і колонка січня <c>Density</c> (місячна, <c>MonthNumber = 1</c>) з формулою
    /// <see cref="Formula"/>; R1 — FG_Internal (C1 = 1), R2 — LPG_HMB (C1 = 2); у базі — застарілі нулі.
    /// </summary>
    private void Arrange(long documentId, int period)
    {
        var key = new PeriodKey(period);
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = builder.Sheet("Land");
        var table = builder.Table(sheet, "Main");
        _streamId = builder.Column(table, "Stream", CellDataType.String).Id;
        _c1Id = builder.Column(table, "C1").Id;
        var result = builder.Column(table, "Density", CellDataType.Formula);
        result.SetMonth(true, 1);
        _resultId = result.Id;
        builder.Row(table, "R1", 1);
        builder.Row(table, "R2", 2);
        _formula = builder.Formula(table, Formula, column: result);
        _formula.SetEvaluationOrder(0);

        _metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(builder.Build());

        var instance = new TableInstanceRef(MainInstance, documentId, table.Id, Version, period);
        _rows.ResolveTableInstanceAsync(MainInstance, Arg.Any<CancellationToken>()).Returns(instance);
        _rows.GetTableInstancesAsync(documentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns([instance]);
        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [MainInstance] = new Dictionary<string, long> { ["R1"] = FirstRowId, ["R2"] = FirstRowId + 1 },
            });

        var year = period / 100;
        _periods.FindPeriodBoundsAsync(documentId, period, Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(year, 1, 1), new DateOnly(year, 1, 31)));

        CellRecord Cell(long rowId, int columnId, CellValueData value) => new(new CellAddress(key, rowId, columnId), table.Id, value);
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [MainInstance] =
                [
                    Cell(FirstRowId, _streamId, new CellValueData { ValueString = "FG_Internal" }),
                    Cell(FirstRowId + 1, _streamId, new CellValueData { ValueString = "LPG_HMB" }),
                    Cell(FirstRowId, _c1Id, new CellValueData { ValueNumeric = 1m }),
                    Cell(FirstRowId + 1, _c1Id, new CellValueData { ValueNumeric = 2m }),
                    Cell(FirstRowId, _resultId, new CellValueData { ValueNumeric = 0m, IsCalculated = true }),
                    Cell(FirstRowId + 1, _resultId, new CellValueData { ValueNumeric = 0m, IsCalculated = true }),
                ],
            });

        List<FormulaDependency> dependencies = [];
        var order = 0;
        foreach (var row in new[] { "R1", "R2" })
        {
            dependencies.Add(FormulaDependency.ForFormula(_formula.Id, 0, table.Id, row, _streamId, null, null, order++));
            dependencies.Add(FormulaDependency.ForFormula(_formula.Id, 0, table.Id, row, _c1Id, null, null, order++));
        }

        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(dependencies);
    }
}
