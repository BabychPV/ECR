// tests/Ecr.Application.Tests/Security/LateColumnRuleTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>A common column added in the middle of the year: which approved months it is no part of (<see cref="LateColumnRule"/>).</summary>
[Trait(TestCategories.Stage, TestCategories.Stage3)]
public sealed class LateColumnRuleTests
{
    private const int Jan = 202601;
    private const int Feb = 202602;
    private const int Mar = 202603;
    private const long Table = 7;
    private const int TableDef = 70;
    private const int Added = 701;
    private const int Old = 700;

    /// <summary>MUTATION: drop any of the three conditions of the rule - red.</summary>
    [Theory]
    [InlineData(DocumentStatus.Approved, WorkflowMode.SubmitApprove, true)]
    [InlineData(DocumentStatus.Approved, WorkflowMode.None, false)]
    [InlineData(DocumentStatus.Submitted, WorkflowMode.SubmitApprove, false)] // a submitted month takes the new column
    [InlineData(DocumentStatus.Rejected, WorkflowMode.SubmitApprove, false)]
    [InlineData(DocumentStatus.Draft, WorkflowMode.SubmitApprove, false)]
    public void A_marked_column_is_late_only_while_the_month_is_approved(DocumentStatus status, WorkflowMode workflow, bool late)
        => Assert.Equal(late, LateColumnRule.IsLate(new LateColumnMark(Table, TableDef, Added, Jan, status, workflow)));

    /// <summary>The month itself never shows the column, whatever other months say.</summary>
    [Theory]
    [InlineData(LateRowsOf.Month)]
    [InlineData(LateRowsOf.Page)]
    public void An_approved_month_with_a_page_of_its_own_leaves_the_column_out(LateRowsOf view)
    {
        var column = Assert.Single(LateColumnRule.Of(view, new PeriodKey(Jan), [Mark(Jan)]));

        Assert.True(column.IsLeftOut);
        Assert.Equal([Jan], column.Months);
        Assert.Equal((Table, TableDef, Added), (column.TableInstanceId, column.TableDefId, column.ColumnDefId));
    }

    /// <summary>The value of a yearly page belongs to the open months too: it is shown, and the approved months are named.</summary>
    [Fact]
    public void The_page_of_the_year_shows_the_value_while_one_month_is_open()
    {
        var column = Assert.Single(LateColumnRule.Of(LateRowsOf.Page, new PeriodKey(Jan), [OfYear(Feb), OfYear(Jan)]));

        Assert.False(column.IsLeftOut);
        Assert.Equal([Jan, Feb], column.Months);
    }

    /// <summary>MUTATION: compare with the number of approved months instead of the months of the year - red.</summary>
    [Fact]
    public void The_page_of_the_year_leaves_the_column_out_when_every_month_was_approved_without_it()
        => Assert.True(Assert.Single(
            LateColumnRule.Of(LateRowsOf.Page, new PeriodKey(Jan), [OfYear(Jan), OfYear(Feb), OfYear(Mar)])).IsLeftOut);

    /// <summary>What reads one month of a yearly document reads that month, not its page.</summary>
    [Fact]
    public void One_month_of_the_year_is_judged_by_its_own_approval()
    {
        Assert.True(Assert.Single(LateColumnRule.Of(LateRowsOf.Month, new PeriodKey(Jan), [OfYear(Jan), OfYear(Feb)])).IsLeftOut);
        Assert.Empty(LateColumnRule.Of(LateRowsOf.Month, new PeriodKey(Mar), [OfYear(Jan), OfYear(Feb)]));
    }

    /// <summary>
    /// The column of an approved month is empty in every row: an explicit emptiness, so that neither its value nor the default comes
    /// back. The other column and the other table stay as they are, and the rest of the months has its value.
    /// </summary>
    [Fact]
    public async Task The_content_of_the_month_has_the_column_empty()
    {
        var period = new PeriodKey(Jan);
        var rows = Substitute.For<IRowStore>();
        rows.GetLateRowIdsAsync(default!, default, default, default).ReturnsForAnyArgs(new HashSet<long>());
        rows.GetLateColumnsAsync(default!, default, default, default)
            .ReturnsForAnyArgs([new LateColumn(Table, TableDef, Added, IsLeftOut: true, [Jan])]);
        var rowIds = new Dictionary<long, IReadOnlyDictionary<string, long>>
        {
            [Table] = new Dictionary<string, long> { ["A"] = 1, ["B"] = 2 },
            [Table + 1] = new Dictionary<string, long> { ["C"] = 3 },
        };
        var other = new CellRecord(new CellAddress(period, 3, Added), TableDef + 1, new CellValueData { ValueNumeric = 9 });
        var kept = new CellRecord(new CellAddress(period, 1, Old), TableDef, new CellValueData { ValueNumeric = 5 });
        var cells = new Dictionary<long, IReadOnlyList<CellRecord>>
        {
            [Table] = [kept, new CellRecord(new CellAddress(period, 1, Added), TableDef, new CellValueData { ValueNumeric = 6 })],
            [Table + 1] = [other],
        };

        var month = await LateRows.ContentAsync(rows, LateRowsOf.Month, period, rowIds, cells, default);

        Assert.Equal(
            [(1L, Old, 5m), (1L, Added, null), (2L, Added, (decimal?)null)],
            month.Cells[Table].Select(c => (c.Address.TableRowId, c.Address.ColumnDefId, c.Value.ValueNumeric)).Order());
        Assert.All(month.Cells[Table].Where(c => c.Address.ColumnDefId == Added), c => Assert.True(c.Value.IsEmpty));
        Assert.Equal([other], month.Cells[Table + 1]);
        Assert.Equal([Added], month.LateColumnsOf(Table));
        Assert.Empty(month.LateColumnsOf(Table + 1));
    }

    /// <summary>A column that is late for some months only of a yearly page changes nothing in what was read.</summary>
    [Fact]
    public async Task The_page_of_the_year_keeps_what_was_read()
    {
        var period = new PeriodKey(Jan);
        var rows = Substitute.For<IRowStore>();
        rows.GetLateRowIdsAsync(default!, default, default, default).ReturnsForAnyArgs(new HashSet<long>());
        rows.GetLateColumnsAsync(default!, default, default, default)
            .ReturnsForAnyArgs([new LateColumn(Table, TableDef, Added, IsLeftOut: false, [Jan])]);
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds = new Dictionary<long, IReadOnlyDictionary<string, long>>
        {
            [Table] = new Dictionary<string, long> { ["A"] = 1 },
        };
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cells = new Dictionary<long, IReadOnlyList<CellRecord>>
        {
            [Table] = [new CellRecord(new CellAddress(period, 1, Added), TableDef, new CellValueData { ValueNumeric = 6 })],
        };

        var page = await LateRows.ContentAsync(rows, LateRowsOf.Page, period, rowIds, cells, default);

        Assert.Same(cells, page.Cells);
        Assert.Empty(page.LateColumnsOf(Table));
    }

    /// <summary>
    /// A year sheet with its months in rows: the row of an approved month is that month, so its cell of the column is empty; the rows
    /// of the open months and the rows without a month keep theirs.
    /// </summary>
    /// <remarks>MUTATION: ask only <c>IsLeftOut</c> in <c>LateCells</c> - red.</remarks>
    [Fact]
    public void A_row_of_an_approved_month_has_the_column_empty_on_the_page_of_the_year()
    {
        var template = new TemplateBuilder();
        var table = template.Table(template.Sheet("S"), "T", layout: TableLayoutKind.PerPeriodInstance);
        template.Row(table, "JANUARY").SetMonthNumber(1);
        template.Row(table, "FEBRUARY").SetMonthNumber(2);
        template.Row(table, "TOTAL");
        var period = new PeriodKey(Jan);
        var rowIds = new Dictionary<string, long> { ["JANUARY"] = 1, ["FEBRUARY"] = 2, ["TOTAL"] = 3 };
        List<CellRecord> cells =
            [.. rowIds.Values.Select(row => new CellRecord(new CellAddress(period, row, Added), TableDef, new CellValueData { ValueNumeric = row }))];

        var late = LateCells.Of(table, period, [new LateColumn(Table, TableDef, Added, IsLeftOut: false, [Jan])]);

        Assert.Equal(["JANUARY"], rowIds.Keys.Where(row => late.IsEmpty(row, Added)));
        Assert.DoesNotContain(rowIds.Keys, row => late.IsEmpty(row, Old));
        Assert.Equal(
            [(1L, null), (2L, 2m), (3L, (decimal?)3m)],
            late.Empty(cells, rowIds).Select(c => (c.Address.TableRowId, c.Value.ValueNumeric)).Order());
        Assert.Empty(late.LeftOut);
    }

    private static LateColumnMark Mark(int month)
        => new(Table, TableDef, Added, month, DocumentStatus.Approved, WorkflowMode.SubmitApprove);

    /// <summary>A mark of a yearly document whose calendar has three months.</summary>
    private static LateColumnMark OfYear(int month) => Mark(month) with { MonthsOfYearPage = 3 };
}
