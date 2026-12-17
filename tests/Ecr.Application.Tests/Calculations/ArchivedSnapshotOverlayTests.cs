// tests/Ecr.Application.Tests/Calculations/ArchivedSnapshotOverlayTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ project-window етап 7, §10.4 (P6): накладення чисел методологій на зріз (<see cref="CalculatedCellOverlay"/>,
/// <see cref="MonthRowResultOverlay"/>) для періоду з маркером знімка бере прив'язки й числа ЗНІМКА
/// (<see cref="IArchivedCalculationSnapshot"/>), а для періоду без маркера — живі, як і досі.
/// </summary>
/// <remarks>
/// Мутації (локально): читати живі числа й для періоду зі знімком — червоний «знімок_замість_живих»; брати живі прив'язки
/// для періоду зі знімком — червоний «знімок_замість_живих» (живих прив'язок у ньому немає); читати знімок і без маркера —
/// червоний «без_маркера_наживо».
/// </remarks>
public sealed class ArchivedSnapshotOverlayTests
{
    private const long DocumentId = 77;
    private const int PeriodKeyValue = 204501;
    private const long InstanceId = 900;
    private const int TableDefId = 450;
    private const int EmissionColumnId = 4501;
    private const int JanuaryId = 4511;

    private static readonly PeriodKey Period = new(PeriodKeyValue);

    private static readonly IReadOnlyDictionary<string, long> Rows =
        new Dictionary<string, long>(StringComparer.Ordinal) { ["R1"] = 1, ["F_GCV"] = 2 };

    /// <summary>Таблиця «місяці в колонках»: F_GCV — рядок шаблону «лише для читання» (розрахунковий, ✎ no-hardcode PR11).</summary>
    private static TableDef MonthTable()
    {
        var table = new TableDef(1, EcrCode.Create("T"), new LocalizedText(), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(table, TableDefId);
        table.AddRow(new RowDef(TableDefId, RowKey.Create("R1"), 1, new LocalizedText(), RowKind.Item));
        var calculated = new RowDef(TableDefId, RowKey.Create("F_GCV"), 2, new LocalizedText(), RowKind.Item);
        CalculatedRowFixture.Mark(calculated);
        table.AddRow(calculated);
        return table;
    }

    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly ICalculationResultStore _results = Substitute.For<ICalculationResultStore, ICurrentResultFilterReader>();
    private readonly IArchivedCalculationSnapshot _snapshot = Substitute.For<IArchivedCalculationSnapshot>();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "project-window §10.4 (P6)")]
    public async Task Колонка_Calculated_періоду_зі_знімком_бере_прив_язку_й_число_знімка_а_не_живі()
    {
        Snapshot(true);
        _snapshot.GetColumnResultBindingsAsync(PeriodKeyValue, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns([new ColumnResultBinding(TableDefId, EmissionColumnId, 2, "EMISSION", "{}", [5])]);
        _snapshot.ReadCurrentAsync(DocumentId, PeriodKeyValue, Arg.Any<CurrentResultFilter?>(), Arg.Any<CancellationToken>())
            .Returns([new CalculationResultRow(5, "R1", "EMISSION", 7.5m, 8, null, InstanceId)]);

        // Живе вже інше: прив'язку знято, число перераховано — у зріз архівного періоду це не потрапляє.
        _methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns([new ColumnResultBinding(TableDefId, EmissionColumnId, 2, "OUT_X", "{}", [5])]);
        LiveResults(new CalculationResultRow(5, "R1", "OUT_X", 999m, 8, null, InstanceId));

        var cells = await OverlayAsync();

        Assert.Equal(7.5m, Value(cells, 1, EmissionColumnId));
        await _methodologies.DidNotReceiveWithAnyArgs().GetColumnResultBindingsAsync(default!, default);
        await ((ICurrentResultFilterReader)_results).DidNotReceiveWithAnyArgs().ReadCurrentMatchingAsync(default, default, default!, default);
        await _results.DidNotReceiveWithAnyArgs().ReadCurrentAsync(default, default, default);

        // Звуження знімка — те саме, що й живого: екземпляр, вихід і версії прив'язки.
        await _snapshot.Received(1).ReadCurrentAsync(
            DocumentId, PeriodKeyValue,
            Arg.Is<CurrentResultFilter?>(f => f != null && f.TableInstanceIds.Contains(InstanceId)
                                              && f.OutputCodes.Contains("EMISSION") && f.MethodologyVersionIds.Contains(5)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "project-window §10.4 (P6)")]
    public async Task Період_без_маркера_читає_живі_прив_язки_й_числа()
    {
        Snapshot(false);
        _methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns([new ColumnResultBinding(TableDefId, EmissionColumnId, 2, "EMISSION", "{}", [5])]);
        LiveResults(new CalculationResultRow(5, "R1", "EMISSION", 20m, 8, null, InstanceId));

        var cells = await OverlayAsync();

        Assert.Equal(20m, Value(cells, 1, EmissionColumnId));
        await _snapshot.DidNotReceiveWithAnyArgs().GetColumnResultBindingsAsync(default, default!, default);
        await _snapshot.DidNotReceiveWithAnyArgs().ReadCurrentAsync(default, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "project-window §10.4 (P6)")]
    public async Task Таблиця_без_колонок_Calculated_не_питає_навіть_маркера()
    {
        var overlay = new CalculatedCellOverlay(_methodologies, _results, snapshot: _snapshot);

        await overlay.ApplyAsync(
            DocumentId, PeriodKeyValue,
            [new OverlayTable(InstanceId, TableDefId, Rows, [], new HashSet<int>())],
            CancellationToken.None);

        await _snapshot.DidNotReceiveWithAnyArgs().IsSnapshotPeriodAsync(default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "project-window §10.4 (P6)")]
    public async Task Рядок_F_місячної_таблиці_періоду_зі_знімком_бере_число_знімка()
    {
        Snapshot(true);
        _snapshot.GetColumnResultBindingsAsync(PeriodKeyValue, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns([new ColumnResultBinding(TableDefId, JanuaryId, 2, "M01", "{}", [5])]);
        _snapshot.ReadCurrentAsync(DocumentId, PeriodKeyValue, Arg.Any<CurrentResultFilter?>(), Arg.Any<CancellationToken>())
            .Returns([new CalculationResultRow(5, "F_GCV", "M01", 38.5m, 8, null, InstanceId)]);
        _methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns([]);
        LiveResults(new CalculationResultRow(5, "F_GCV", "M01", 999m, 8, null, InstanceId));

        var cells = await new MonthRowResultOverlay(_methodologies, _results, snapshot: _snapshot).ApplyAsync(
            DocumentId, PeriodKeyValue, InstanceId, MonthTable(), Rows, [],
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["M01"] = JanuaryId },
            CancellationToken.None);

        Assert.Equal(38.5m, Value(cells, 2, JanuaryId));
        await ((ICurrentResultFilterReader)_results).DidNotReceiveWithAnyArgs().ReadCurrentMatchingAsync(default, default, default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "project-window §10.4 (P6)")]
    public async Task Рядок_F_періоду_без_маркера_читає_живе()
    {
        Snapshot(false);
        _methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns([new ColumnResultBinding(TableDefId, JanuaryId, 2, "M01", "{}", [5])]);
        LiveResults(new CalculationResultRow(5, "F_GCV", "M01", 39.1m, 8, null, InstanceId));

        var cells = await new MonthRowResultOverlay(_methodologies, _results, snapshot: _snapshot).ApplyAsync(
            DocumentId, PeriodKeyValue, InstanceId, MonthTable(), Rows, [],
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["M01"] = JanuaryId },
            CancellationToken.None);

        Assert.Equal(39.1m, Value(cells, 2, JanuaryId));
        await _snapshot.DidNotReceiveWithAnyArgs().ReadCurrentAsync(default, default, default, default);
    }

    private void Snapshot(bool marked)
        => _snapshot.IsSnapshotPeriodAsync(PeriodKeyValue, Arg.Any<CancellationToken>()).Returns(marked);

    private void LiveResults(params CalculationResultRow[] rows)
        => ((ICurrentResultFilterReader)_results)
            .ReadCurrentMatchingAsync(DocumentId, PeriodKeyValue, Arg.Any<CurrentResultFilter>(), Arg.Any<CancellationToken>())
            .Returns(rows);

    private async Task<IReadOnlyList<CellRecord>> OverlayAsync()
    {
        var result = await new CalculatedCellOverlay(_methodologies, _results, snapshot: _snapshot).ApplyAsync(
            DocumentId, PeriodKeyValue,
            [new OverlayTable(InstanceId, TableDefId, Rows, [], new HashSet<int> { EmissionColumnId })],
            CancellationToken.None);
        return result[InstanceId];
    }

    private static decimal? Value(IReadOnlyList<CellRecord> cells, long rowId, int columnId)
        => cells.SingleOrDefault(c => c.Address == new CellAddress(Period, rowId, columnId))?.Value.ValueNumeric;
}
