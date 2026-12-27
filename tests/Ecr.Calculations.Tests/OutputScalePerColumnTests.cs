// tests/Ecr.Calculations.Tests/OutputScalePerColumnTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// Скільки знаків несе результат методології — конфігурація колонки-приймача,
/// а не константа рушія (пряме рішення людини 2026-09-20: «має бути 16 знаків
/// у звіті, це конфігурація комірки»).
/// </summary>
/// <remarks>
/// ⛔ Що було: <c>NumericPolicy.OutputScale => 6</c> — одне число на всю
/// систему. Наслідок був найтихішим із можливих: колонка, оголошена з іншим
/// масштабом, отримувала рівно ті самі шість знаків, а сьомий і далі зникали
/// без жодної помилки — побачити це можна було тільки звіркою з чинною
/// системою, конвеєр якої несе шістнадцять (<c>decimal(25,16)</c>).
///
/// ⚠ Масштаб тут береться з живого <see cref="ColumnDef"/>, а не пишеться
/// числом у словник: перевіряти треба саме те, що знаки задає конфігурація
/// колонки.
/// </remarks>
public sealed class OutputScalePerColumnTests
{
    private const int MethodologyId = 77;
    private const int VersionId = 78;
    private const long DocumentId = 700;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Колонка_зі_Scale_2_обрізає_результат_до_двох_знаків()
    {
        var column = Column(scale: 2);

        var value = await RunAsync(column.Scale);

        // 1 / 3 = 0.3333… у колонці на два знаки — 0.33.
        Assert.Equal(0.33m, value);

        // ⚠ Контроль до мутації «ігнорувати ColumnDef.Scale»: без нього тест
        // пройшов би й на рушії, який усім віддає замовчування.
        Assert.NotEqual(DefaultScaleValue, value);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Колонка_без_масштабу_лишає_всі_шістнадцять_знаків()
    {
        // Колонка створена і НЕ оголошує масштабу — рівно те, як виглядає
        // більшість обчислюваних колонок шаблону.
        var column = Column(scale: null);
        Assert.Null(column.Scale);

        var value = await RunAsync(column.Scale);

        // ⛔ Шістнадцять знаків літералом, а не через константу рушія: число —
        // вимога, а не деталь реалізації.
        Assert.Equal(0.3333333333333333m, value);

        // ⛔ І саме те число, яке віддавала константа 6. Воно тут як опис
        // дефекту, а не як очікування: сьомий знак і далі зникали мовчки.
        Assert.NotEqual(0.333333m, value);
    }

    /// <summary>
    /// 1/3 t in a column in kg with two digits: converted first and rounded after that (333.33, not 330). A row of another table and a row of no
    /// document keep the unit of the result.
    /// </summary>
    [Theory]
    [InlineData(3, 333.33, 1)]
    [InlineData(4, 0.33, 2)]
    [InlineData(null, 0.33, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task A_result_is_converted_to_the_unit_of_its_column_before_it_is_rounded(int? tableDefId, double expected, int expectedUnitId)
    {
        var value = await RunValueAsync(2, outputUnitId: 2, tableDefId, [new OutputColumnUnit("total", 3, 1)]);

        Assert.Equal(((decimal)expected, expectedUnitId), (value.Value, value.UnitId));
    }

    /// <summary>The formula gives 1/3 (t) and the page shows 333.33 (kg): the steps say where the second number comes from, and only then.</summary>
    [Theory]
    [InlineData(3, "stored in kg", 333.33)]
    [InlineData(4, null, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task The_steps_name_the_number_that_is_stored_in_another_unit(int tableDefId, string? expression, double? stored)
    {
        var output = await RunOutputAsync(2, outputUnitId: 2, tableDefId, [new OutputColumnUnit("total", 3, 1)], TraceLevel.Full);

        var last = output.Trace[^1];
        Assert.Equal("Total", last.StepCode);
        Assert.Equal(stored is null ? 1 : 2, output.Trace.Count);
        Assert.Equal(expression ?? "@Jan / 3", last.Expression);
        Assert.True(stored is null || last.Value == (decimal)stored);
    }

    /// <summary>Значення з шістнадцятьма знаками — те, що дає замовчування.</summary>
    private const decimal DefaultScaleValue = 0.3333333333333333m;

    /// <summary>
    /// Обчислювана колонка-приймач із заданим масштабом.
    /// </summary>
    /// <param name="scale"><c>null</c> — колонка масштабу не оголошує.</param>
    private static ColumnDef Column(byte? scale)
    {
        var column = new ColumnDef(
            tableDefId: 3,
            EcrCode.Create("Total"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Total" }),
            ordinal: 0,
            CellDataType.Calculated);

        column.SetNumericFormat(scale is null ? null : (byte)28, scale);
        return column;
    }

    /// <summary>
    /// Виконує методологію з єдиною формулою <c>@Jan / 3</c> на <c>@Jan = 1</c>.
    /// </summary>
    /// <param name="scale">Масштаб колонки-приймача, як його бачить прив'язка.</param>
    /// <remarks>
    /// ⚠ <c>Strict</c> навмисно: наскрізний <c>decimal</c> дає 1/3 з повними
    /// 28 знаками, тож усе, що видно на виході, — робота саме округлення, а не
    /// залишок подвійної точності.
    /// </remarks>
    private static async Task<decimal> RunAsync(byte? scale) => (await RunValueAsync(scale)).Value;

    private static async Task<CalculationOutputValue> RunValueAsync(
        byte? scale, int outputUnitId = 1, int? tableDefId = null, IReadOnlyList<OutputColumnUnit>? columnUnits = null)
        => Assert.Single((await RunOutputAsync(scale, outputUnitId, tableDefId, columnUnits, TraceLevel.Off)).Values);

    private static async Task<CalculationOutput> RunOutputAsync(
        byte? scale, int outputUnitId, int? tableDefId, IReadOnlyList<OutputColumnUnit>? columnUnits, TraceLevel traceLevel)
    {
        var formula = new MethodologyFormula(VersionId, EcrCode.Create("Total"), "@Jan / 3");
        formula.SetEvaluationOrder(1);

        var store = Substitute.For<IMethodologyStore>();
        store.GetFormulasAsync(VersionId, Arg.Any<CancellationToken>()).Returns([formula]);
        store.GetOutputsAsync(VersionId, Arg.Any<CancellationToken>())
             .Returns([new MethodologyOutput(VersionId, EcrCode.Create("Total"), outputUnitId)]);
        store.GetSubstancesAsync(VersionId, Arg.Any<CancellationToken>()).Returns([]);

        var bindings = Substitute.For<ICalculationBindingStore>();
        bindings.ListOutputScalesAsync(MethodologyId, Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, byte?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Total"] = scale,
                });

        bindings.ListOutputColumnUnitsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<int, IReadOnlyList<OutputColumnUnit>> { [MethodologyId] = columnUnits ?? [] });

        var module = new GenericCalculationModule(
            new RealFormulaEngine(),
            store,
            new ConstantResolver(Substitute.For<IConstantStore>()),
            new CalendarContext(),
            Units(),
            Periods(),
            bindings);

        var descriptor = new MethodologyDescriptor(
            MethodologyId,
            MethodologyVersionId: VersionId,
            Code: "SCALE_TEST",
            VersionNumber: "1.0.0.0",
            Level: CalculationLevel.Configuration,
            NumericMode: NumericMode.Strict,
            CalendarMode: CalendarMode.Actual,
            TraceLevel: traceLevel);

        var input = new CalculationInput(
            descriptor,
            DocumentId,
            TableInstanceId: 500,
            PeriodKey: new PeriodKey(202601),
            SourceRowKey: "7001001",
            Arguments: [new CalculationArgument("Jan", 1m, null, null)])
        {
            TableDefId = tableDefId,
        };

        return await module.ExecuteAsync(input, CancellationToken.None);
    }

    private static IPeriodStore Periods()
    {
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(DocumentId, 202601, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        return periods;
    }

    private static IUnitCatalog Units()
    {
        var catalog = Substitute.For<IUnitCatalog>();
        catalog.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
            {
                ["kg"] = new(1, "kg", 1, 1m),
                ["t"] = new(2, "t", 1, 1000m),
            },
            new Dictionary<string, int>(StringComparer.Ordinal)));

        return catalog;
    }
}
