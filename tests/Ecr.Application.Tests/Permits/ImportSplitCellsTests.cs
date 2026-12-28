using Ecr.Application.Common;
using Ecr.Application.Permits.History;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Permits;

/// <summary>
/// fx-import-split-month: which cells of a workbook are divided between permits — months in columns, sheet copies — and that finding
/// them costs the same number of reads for one cell and for thousands.
/// </summary>
public sealed class ImportSplitCellsTests
{
    private const int TableId = 7;
    private const int PermitColumn = 100;
    private const long DocumentId = 3;
    private const long PermitA = 501;
    private const long PermitB = 502;
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IPermitHistoryStore _history = Substitute.For<IPermitHistoryStore>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IDocumentHeaderStore _headers = Substitute.For<IDocumentHeaderStore>();
    private readonly IPermitRegistryIndex _targets = Substitute.For<IPermitRegistryIndex>();

    public ImportSplitCellsTests()
    {
        _targets.PermitTargetIdsAsync(Arg.Any<CancellationToken>()).Returns(new HashSet<int> { 9 });
        _registries.FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns([]);
        _history.PartsAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        _history.ListAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns([]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task Only_the_shared_month_of_the_right_sheet_copy_is_set_aside()
    {
        // The row of copy 1 changes its permit on 15 September; copy 2 has the same table and row key and one permit.
        Shares(copy: 1, "R1", new DateOnly(2026, 9, 15));
        var writes = new Dictionary<ImportCellAddress, bool>
        {
            [new(TableId, 1, "R1", 8)] = true,
            [new(TableId, 1, "R1", 9)] = true,
            [new(TableId, 1, "R1", 10)] = true,
            [new(TableId, 2, "R1", 9)] = true,
        };

        var found = await FindAsync(writes).ConfigureAwait(true);

        var (cell, parts) = Assert.Single(found);
        Assert.Equal(new ImportCellAddress(TableId, 1, "R1", 9), cell);
        Assert.Equal(
            [(new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 14)), (new DateOnly(2026, 9, 15), new DateOnly(2026, 9, 30))],
            parts!.Select(p => (p.DayFrom, p.DayTo)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task An_empty_cell_is_divided_only_where_parts_are_entered()
    {
        Shares(copy: null, "R1", new DateOnly(2026, 9, 15));
        Shares(copy: null, "R2", new DateOnly(2026, 9, 15));
        _history.PartsAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(
            [Part("R1", 202609, 1, 5m), Part("R1", 202609, 2, null), Part("R2", 202609, 1, null)]);
        var writes = new Dictionary<ImportCellAddress, bool>
        {
            [new(TableId, null, "R1", 9)] = false,
            [new(TableId, null, "R2", 9)] = false,
        };

        var found = await FindAsync(writes).ConfigureAwait(true);

        var (cell, parts) = Assert.Single(found);
        Assert.Equal("R1", cell.RowKey);
        Assert.Equal([5m, null], parts!.Select(p => p.Value));
    }

    /// <summary>Mutation: read the parts or the history per table or per row: 1 and 3 000 cells cost differently.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "fx-import-split-month")]
    [InlineData(1)]
    [InlineData(3_000)]
    public async Task The_number_of_reads_does_not_depend_on_the_number_of_cells(int rows)
    {
        Shares(copy: null, "R0", new DateOnly(2026, 9, 15));
        var writes = Enumerable.Range(0, rows)
            .ToDictionary(i => new ImportCellAddress(TableId, null, $"R{i}", 9), _ => true);

        Assert.Single(await FindAsync(writes).ConfigureAwait(true));

        await _history.Received(1).PartsAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).ConfigureAwait(true);
        await _history.Received(1).ListAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).ConfigureAwait(true);
        await _registries.Received(1).FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).ConfigureAwait(true);
        Assert.Empty(_periods.ReceivedCalls());
        Assert.Empty(_headers.ReceivedCalls());
    }

    /// <summary>
    /// F313: a number over a calculated one goes in whole, as it does on the page; over an entered number the parts are asked for. One rule, whatever
    /// the number of cells.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F313")]
    [InlineData(true, 1, 0)]
    [InlineData(true, 1_000, 0)]
    [InlineData(false, 1, 1)]
    public async Task A_number_over_a_calculated_one_is_not_set_aside(bool calculated, int rows, int expected)
    {
        Shares(copy: null, "R0", new DateOnly(2026, 9, 15));
        var writes = Enumerable.Range(0, rows).ToDictionary(i => new ImportCellAddress(TableId, null, $"R{i}", 9), _ => true);

        var found = await FindAsync(writes, storedOf: _ => new CellValueData { ValueNumeric = 12m, IsCalculated = calculated }).ConfigureAwait(true);

        Assert.Equal(expected, found.Count);
    }

    /// <summary>A divided number is set aside whoever gave it: one number would take its parts away unseen.</summary>
    [Fact]
    [Trait("Requirement", "F313")]
    public async Task A_number_with_parts_of_its_own_is_set_aside_also_over_a_formula()
    {
        Shares(copy: null, "R1", new DateOnly(2026, 9, 15));
        _history.PartsAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(
            [Part("R1", 202609, 1, 5m), Part("R1", 202609, 2, 7m)]);

        var found = await FindAsync(
            new Dictionary<ImportCellAddress, bool> { [new(TableId, null, "R1", 9)] = true },
            storedOf: _ => new CellValueData { ValueNumeric = 12m }).ConfigureAwait(true);

        Assert.Single(found);
    }

    /// <summary>Who may not see the permit column gets the address of the cell and nothing about the permits.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "fx-import-split-month")]
    public async Task A_hidden_permit_column_hides_the_parts_and_the_names_are_not_even_read()
    {
        Shares(copy: null, "R1", new DateOnly(2026, 9, 15));

        var found = await FindAsync(
            new Dictionary<ImportCellAddress, bool> { [new(TableId, null, "R1", 9)] = true }, column => column != PermitColumn).ConfigureAwait(true);

        Assert.Null(Assert.Single(found).Value);
        await _registries.DidNotReceive().FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).ConfigureAwait(true);
    }

    /// <summary>
    /// F05: a year sheet keeps a table without months in its columns once, in January. A workbook of September holds its numbers too: only the one of a row
    /// of September is divided there.
    /// </summary>
    /// <param name="rowMonth">The month of the row.</param>
    /// <param name="hasEarlierMonth">The year has months before September; else September itself keeps the table.</param>
    /// <param name="kind">Periods of the project: only one of months keeps a number for the others.</param>
    /// <param name="divided">Whether the number is set aside.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Finding", "F05")]
    [InlineData(null, true, PeriodKind.Monthly, false)]
    [InlineData(4, true, PeriodKind.Monthly, false)]
    [InlineData(9, true, PeriodKind.Monthly, true)]
    [InlineData(null, false, PeriodKind.Monthly, true)]
    [InlineData(null, true, PeriodKind.Custom, true)]
    public async Task A_number_kept_once_a_year_is_set_aside_only_in_the_month_of_its_row(
        int? rowMonth, bool hasEarlierMonth, PeriodKind kind, bool divided)
    {
        _periods.FindPeriodKindAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(kind);
        Shares(copy: null, "R1", new DateOnly(2026, 9, 15));
        _periods.FindPeriodBoundsAsync(DocumentId, 202609, Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30)));
        _periods.FindPeriodStatesAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>().ToDictionary(p => p, _ => hasEarlierMonth ? PeriodState.Open : (PeriodState?)null));
        var (table, snapshot) = KeptOnce(rowMonth);

        var found = await new ImportSplitCells(_history, _registries, Substitute.For<ICurrentUser>(), _periods, _targets, _headers)
            .FindAsync(
                DocumentId, new PeriodKey(202609), snapshot, [table], new Dictionary<ImportCellAddress, bool> { [new(TableId, null, "R1", 1)] = true },
                _ => PermitA, _ => true, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(divided ? 1 : 0, found.Count);
    }

    /// <summary>
    /// F05: the number of a row of another month is in every workbook, and the write asks for its division by the month of the row. So it is set aside with
    /// the days of that month, or a workbook of September would be refused as a whole.
    /// </summary>
    /// <param name="rowMonth">The month of the row; none - January keeps the number.</param>
    /// <param name="month">The month the permit changes in, on the 15th.</param>
    /// <param name="stored">The parts are stored and the cell of the workbook is empty.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Finding", "F05")]
    [InlineData(4, 4, false)]
    [InlineData(4, 4, true)]
    [InlineData(null, 1, false)]
    [InlineData(null, 1, true)]
    public async Task A_number_of_another_month_is_set_aside_with_the_parts_of_its_own_month(int? rowMonth, int month, bool stored)
    {
        var (first, change, last) = (new DateOnly(2026, month, 1), new DateOnly(2026, month, 15), new DateOnly(2026, month, DateTime.DaysInMonth(2026, month)));
        Shares(copy: null, "R1", change);
        _periods.FindPeriodBoundsAsync(DocumentId, 202609, Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30)));
        _periods.FindPeriodStatesAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>().ToDictionary(p => p, _ => (PeriodState?)PeriodState.Open));
        CellPermitPart[] parts = stored
            ? [
                new(202600 + month, DocumentId, TableId, null, "R1", 1, 1, PermitA, first, change.AddDays(-1), 5m),
                new(202600 + month, DocumentId, TableId, null, "R1", 1, 2, PermitB, change, last, 7m),
            ]
            : [];
        _history.PartsAsync(DocumentId, Arg.Is<IReadOnlyCollection<int>>(k => k.Contains(202600 + month)), Arg.Any<CancellationToken>()).Returns(parts);
        var (table, snapshot) = KeptOnce(rowMonth);

        var found = await new ImportSplitCells(_history, _registries, Substitute.For<ICurrentUser>(), _periods, _targets, _headers)
            .FindAsync(
                DocumentId, new PeriodKey(202609), snapshot, [table], new Dictionary<ImportCellAddress, bool> { [new(TableId, null, "R1", 1)] = !stored },
                _ => PermitA, _ => true, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(
            [(first, change.AddDays(-1), stored ? 5m : (decimal?)null), (change, last, stored ? 7m : (decimal?)null)],
            Assert.Single(found).Value!.Select(p => (p.DayFrom, p.DayTo, p.Value)));
        await _periods.Received(1).FindPeriodBoundsAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).ConfigureAwait(true);
    }

    /// <summary>A year sheet with a table without months in its columns: one number (column 1), the permit, and the row R1.</summary>
    private static (TableDef Table, TemplateVersionSnapshot Snapshot) KeptOnce(int? rowMonth)
    {
        var table = new TableDef(1, EcrCode.Create("ONCE"), Text("Once"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, TableId);
        var number = new ColumnDef(TableId, EcrCode.Create("QTY"), Text("Quantity"), 1, CellDataType.Decimal);
        SetId(number, 1);
        table.AddColumn(number);
        var permit = new ColumnDef(TableId, EcrCode.Create("PERMIT"), Text("Permit"), 2, CellDataType.Lookup);
        SetId(permit, PermitColumn);
        permit.SetLookup(9);
        table.AddColumn(permit);
        var sheet = new SheetDef(1, EcrCode.Create("S"), Text("S"), 1);
        sheet.AddTable(table);
        var row = new RowDef(TableId, RowKey.Create("R1"), 1, Text("One"), RowKind.Item);
        row.SetMonthNumber((byte?)rowMonth);
        table.AddRow(row);
        return (table, new TemplateVersionSnapshot(
            1, 0, [sheet], table.Columns.ToDictionary(c => c.Id), new Dictionary<(int TableDefId, string RowKey), RowDef> { [(TableId, "R1")] = row })
        {
            YearLayout = true,
        });
    }

    private readonly List<PermitSegmentRecord> _segments = [];

    private void Shares(long? copy, string rowKey, DateOnly from)
    {
        _segments.Add(new PermitSegmentRecord(
            PermitSegment.ForRow(DocumentId, TableId, copy, rowKey, PermitColumn, from, PermitB, 1, Now), null));
        _history.ListAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_segments);
    }

    private static CellPermitPart Part(string rowKey, int month, byte no, decimal? value) => new(
        month, DocumentId, TableId, null, rowKey, 9, no, no == 1 ? PermitA : PermitB,
        new DateOnly(2026, 9, no == 1 ? 1 : 15), new DateOnly(2026, 9, no == 1 ? 14 : 30), value);

    private Task<IReadOnlyDictionary<ImportCellAddress, IReadOnlyList<ImportSplitPart>?>> FindAsync(
        Dictionary<ImportCellAddress, bool> writes, Func<int, bool>? canRead = null, Func<ImportCellAddress, CellValueData?>? storedOf = null)
        => new ImportSplitCells(_history, _registries, Substitute.For<ICurrentUser>(), _periods, _targets, _headers)
            .FindAsync(DocumentId, new PeriodKey(202601), Snapshot(), [Table()], writes, _ => PermitA, canRead ?? (_ => true), CancellationToken.None,
                storedOf);

    private static TemplateVersionSnapshot Snapshot()
    {
        var sheet = new SheetDef(1, EcrCode.Create("S"), Text("S"), 1);
        sheet.AddTable(Table());
        return new TemplateVersionSnapshot(1, 0, [sheet], Table().Columns.ToDictionary(c => c.Id), new Dictionary<(int TableDefId, string RowKey), RowDef>());
    }

    /// <summary>A yearly table: columns 1..12 are the months, column 100 is the permit.</summary>
    private static TableDef Table()
    {
        var table = new TableDef(1, EcrCode.Create("MONTHS"), Text("Months"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Mixed);
        SetId(table, TableId);
        for (byte month = 1; month <= 12; month++)
        {
            var column = new ColumnDef(TableId, EcrCode.Create($"M{month}"), Text($"M{month}"), month, CellDataType.Decimal);
            SetId(column, month);
            column.SetMonth(isMonthColumn: true, monthNumber: month);
            table.AddColumn(column);
        }

        var permit = new ColumnDef(TableId, EcrCode.Create("PERMIT"), Text("Permit"), 20, CellDataType.Lookup);
        SetId(permit, PermitColumn);
        permit.SetLookup(9);
        table.AddColumn(permit);
        return table;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static void SetId(object entity, int id) => entity.GetType().GetProperty("Id")!.SetValue(entity, id);
}
