// tests/Ecr.Infrastructure.Tests/Persistence/LateColumnReaderTests.cs
using System.Runtime.CompilerServices;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// <c>GetLateColumnsAsync</c> on the database: whose approvals it takes for a month, for the page of a year and for a sheet copy, and
/// that it sends one command for any number of tables.
/// </summary>
/// <remarks>
/// MUTATIONS in <c>LateColumnReader</c>: without the copy of the sheet, the layout, the kind of the table or the join of the column to
/// the table - each is red here.
/// </remarks>
[Collection("SqlServer")]
[Trait("Requirement", "fx-common-column-added-mid-year")]
public sealed class LateColumnReaderTests(SqlServerFixture sql)
{
    private const int Jan = 202601;
    private const int Feb = 202602;
    private const int Mar = 202603;

    private static readonly DateTime Now = new(2026, 4, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>Three months, two of them approved without the column.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_page_of_the_year_names_the_approved_months_and_keeps_the_value()
    {
        var w = await ArrangeAsync(TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInColumns);
        var added = w.Document.ColumnDefIds[1];
        await MarkAsync(w, added, DocumentStatus.Approved, Jan, Feb);

        var column = Assert.Single(await LateAsync(w, LateRowsOf.Page, Jan));
        Assert.Equal((w.Document.TableInstanceId, w.Document.TableDefId, added, false),
            (column.TableInstanceId, column.TableDefId, column.ColumnDefId, column.IsLeftOut));
        Assert.Equal([Jan, Feb], column.Months);

        // One month of the same year goes by its own approval.
        Assert.Equal([Jan], Assert.Single(await LateAsync(w, LateRowsOf.Month, Jan)).Months);
        Assert.True(Assert.Single(await LateAsync(w, LateRowsOf.Month, Jan)).IsLeftOut);
        Assert.Empty(await LateAsync(w, LateRowsOf.Month, Mar));

        // No month of the year has the column any more.
        await MarkAsync(w, added, DocumentStatus.Approved, Mar);
        Assert.True(Assert.Single(await LateAsync(w, LateRowsOf.Page, Jan)).IsLeftOut);
    }

    /// <summary>A month with a page of its own is empty there, whatever kind of table; another month is not touched.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance)]
    [InlineData(TemplateLayout.PerMonthCopies, TableLayoutKind.MonthsInColumns)]
    [InlineData(TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInRows)]
    public async Task A_page_of_one_month_leaves_the_column_out(TemplateLayout layout, TableLayoutKind kind)
    {
        var w = await ArrangeAsync(layout, kind);
        await MarkAsync(w, w.Document.ColumnDefIds[1], DocumentStatus.Approved, Jan);

        var column = Assert.Single(await LateAsync(w, LateRowsOf.Page, Jan));
        Assert.True(column.IsLeftOut);
        Assert.Equal([Jan], column.Months);
        Assert.Empty(await LateAsync(w, LateRowsOf.Page, Feb));
    }

    /// <summary>The approval of the original says nothing about a copy of the sheet, and the other way round.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_sheet_copy_goes_by_its_own_approval()
    {
        var w = await ArrangeAsync(TemplateLayout.YearWithMonthColumns, TableLayoutKind.PerPeriodInstance);
        long copy, instanceOfCopy;
        await using (var db = w.Builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(w.Document.DocumentId, w.Document.SheetDefId));
            await db.SaveChangesAsync();
            copy = (await new DocumentSheetCopyStore(db).AddCopyAsync(w.Document.DocumentId, w.Document.SheetDefId, default)).SheetCopyId;
            var store = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now));
            await store.EnsureTableInstancesAsync(w.Document.DocumentId, new PeriodKey(Jan), default);
            instanceOfCopy = await db.TableInstances
                .Where(i => i.PeriodKeyValue == Jan && i.DocumentId == w.Document.DocumentId && i.SheetCopyId == copy)
                .Select(i => i.Id).SingleAsync();
        }

        await MarkAsync(w, w.Document.ColumnDefIds[1], DocumentStatus.Approved, Jan);
        Assert.Empty(await LateAsync(w, LateRowsOf.Page, Jan, instanceOfCopy));

        // The copy has one page per month in every layout, so its value is left out at once.
        await MarkAsync(w, w.Document.ColumnDefIds[2], DocumentStatus.Approved, copy, Jan);
        var ofCopy = Assert.Single(await LateAsync(w, LateRowsOf.Page, Jan, instanceOfCopy));
        Assert.Equal((w.Document.ColumnDefIds[2], true), (ofCopy.ColumnDefId, ofCopy.IsLeftOut));
        Assert.Equal(w.Document.ColumnDefIds[1], Assert.Single(await LateAsync(w, LateRowsOf.Page, Jan)).ColumnDefId);
    }

    /// <summary>Whatever the table holds, only an approval that is in force counts.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(DocumentStatus.Submitted, WorkflowMode.SubmitApprove)]
    [InlineData(DocumentStatus.Approved, WorkflowMode.None)]
    public async Task A_mark_without_an_approval_in_force_hides_nothing(DocumentStatus status, WorkflowMode workflow)
    {
        var w = await ArrangeAsync(TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance);
        await MarkAsync(w, w.Document.ColumnDefIds[1], status, Jan);
        await using (var db = w.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)workflow} WHERE Id = {w.Document.TemplateVersionId}");
        }

        Assert.Empty(await LateAsync(w, LateRowsOf.Month, Jan));
    }

    /// <summary>The price: one command for any number of tables, none for none; a column is named in its own table only.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task One_command_answers_for_all_tables_and_names_each_column_in_its_own()
    {
        var w = await ArrangeAsync(TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance);
        var second = await w.Builder.AddTableAsync(w.Document, TableLayoutKind.PerPeriodInstance, monthColumns: 0);
        await MarkAsync(w, w.Document.ColumnDefIds[1], DocumentStatus.Approved, Jan);
        await AddMarkAsync(w, second.ColumnDefIds[0], Jan);

        IReadOnlyList<LateColumn> late = [];
        var commands = await CommandsAsync(async () =>
            late = await LateAsync(w, LateRowsOf.Month, Jan, w.Document.TableInstanceId, second.TableInstanceId));

        Assert.Equal(1, commands);
        Assert.Equal(
            new[] { (w.Document.TableInstanceId, w.Document.ColumnDefIds[1]), (second.TableInstanceId, second.ColumnDefIds[0]) }.Order(),
            late.Select(c => (c.TableInstanceId, c.ColumnDefId)).Order());
        Assert.Equal(0, await CommandsAsync(() => LateAsync(w, LateRowsOf.Month, Jan, [])));
    }

    /// <summary>The return of the month takes the column in; an approval that comes after it covers the column.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_return_of_the_month_removes_the_marks_of_that_month_only()
    {
        var w = await ArrangeAsync(TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInColumns);
        await MarkAsync(w, w.Document.ColumnDefIds[1], DocumentStatus.Approved, Jan, Feb);

        await using (var db = w.Builder.CreateContext())
        {
            var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == w.Document.DocumentId && a.PeriodKey == Feb);
            await new WorkflowStore(db).ShowHiddenRowsAsync(state, default);
        }

        Assert.Equal([Jan], Assert.Single(await LateAsync(w, LateRowsOf.Page, Jan)).Months);
        Assert.Empty(await LateAsync(w, LateRowsOf.Month, Feb));
    }

    /// <summary>
    /// The page of a table and the fill counters ask for the late columns only where an approval of the year has some: elsewhere no command
    /// goes out for them. A mark of another month counts too, the page of a year goes by all its months.
    /// </summary>
    /// <remarks>MUTATION: compare the approval with the month of the instance instead of its year - the page of January loses the mark of February.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D17")]
    public async Task A_document_without_late_columns_sends_no_command_for_them()
    {
        var w = await ArrangeAsync(TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInColumns);
        var (none, page, fill) = await PageOfJanuaryAsync();
        Assert.False(none);
        Assert.Equal(0, page.Commands);
        Assert.Empty(page.Columns);

        await MarkAsync(w, w.Document.ColumnDefIds[1], DocumentStatus.Approved, Feb);

        var (some, marked, markedFill) = await PageOfJanuaryAsync();
        Assert.True(some);
        Assert.Equal(1, marked.Commands);
        Assert.Equal([Feb], Assert.Single(marked.Columns).Months);
        Assert.Equal(fill + 1, markedFill);

        async Task<(bool? Has, (int Commands, IReadOnlyList<LateColumn> Columns) Page, int Fill)> PageOfJanuaryAsync()
        {
            await using var db = w.Builder.CreateContext();
            var rows = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now));
            var instance = await rows.ResolveTableInstanceAsync(w.Instances[Jan], default);
            IReadOnlyList<LateColumn> columns = [];
            var commands = await CommandsAsync(async () => columns = (await LateRows.CellsOfPageAsync(rows, null!, instance, default)).Columns);
            return (instance.HasLateColumns, (commands, columns),
                await CommandsAsync(() => new TableFillStore(db).GetFillCountsAsync(w.Document.DocumentId, new PeriodKey(Jan), [], default)));
        }
    }

    // ------------------------------------------------------------------ helpers

    private sealed record World(TestDocumentBuilder Builder, TestDocument Document, IReadOnlyDictionary<int, long> Instances);

    private async Task<World> ArrangeAsync(TemplateLayout layout, TableLayoutKind kind)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(Jan, columnCount: 3, rowCount: 2, layoutKind: kind);
        var instances = new Dictionary<int, long> { [Jan] = document.TableInstanceId };
        foreach (var month in new[] { Feb, Mar })
        {
            instances[month] = (await builder.AddPeriodInstanceAsync(document, new PeriodKey(month))).TableInstanceId;
        }

        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(byte)layout} WHERE Id = {document.TemplateVersionId}");
        return new World(builder, document, instances);
    }

    private static Task MarkAsync(World w, int columnDefId, DocumentStatus status, params int[] months)
        => MarkAsync(w, columnDefId, status, sheetCopyId: null, months);

    private static async Task MarkAsync(World w, int columnDefId, DocumentStatus status, long? sheetCopyId, params int[] months)
    {
        await using (var db = w.Builder.CreateContext())
        {
            foreach (var month in months)
            {
                var state = new ApprovalState(w.Document.DocumentId, w.Document.SheetDefId, month, sheetCopyId);
                state.Submit(1, Now);
                if (status == DocumentStatus.Approved)
                {
                    state.Approve(1, Now);
                }

                db.ApprovalStates.Add(state);
            }

            await db.SaveChangesAsync();
        }

        await AddMarkAsync(w, columnDefId, sheetCopyId, months);
    }

    private static Task AddMarkAsync(World w, int columnDefId, params int[] months) => AddMarkAsync(w, columnDefId, sheetCopyId: null, months);

    private static async Task AddMarkAsync(World w, int columnDefId, long? sheetCopyId, int[] months)
    {
        await using var db = w.Builder.CreateContext();
        foreach (var month in months)
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
                SELECT Id, {columnDefId} FROM wf.ApprovalState
                WHERE  DocumentId = {w.Document.DocumentId} AND PeriodKey = {month} AND ISNULL(SheetCopyId, 0) = {sheetCopyId ?? 0};
                """));
        }
    }

    private Task<IReadOnlyList<LateColumn>> LateAsync(World w, LateRowsOf view, int month)
        => LateAsync(w, view, month, w.Instances[month]);

    private async Task<IReadOnlyList<LateColumn>> LateAsync(World w, LateRowsOf view, int month, params long[] instances)
    {
        await using var db = w.Builder.CreateContext();
        return await new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now))
            .GetLateColumnsAsync(instances, new PeriodKey(month), view, default);
    }

    private static async Task<int> CommandsAsync(Func<Task> action)
    {
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
        counter.Tally.Reset();
        Measuring.Value = new StrongBox<bool>(true);
        try
        {
            await action();
        }
        finally
        {
            Measuring.Value = null;
        }

        return counter.Tally.Snapshot().Total;
    }
}
