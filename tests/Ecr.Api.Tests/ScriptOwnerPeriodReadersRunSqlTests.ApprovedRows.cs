using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A methodology of an approved sheet reads the rows of another sheet: a row added or deleted there after the approval marks the month, because
/// a sum or a count over the rows would be another one today. Records that say nothing of a row do not.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string ApprovedRows = "approved-input-row-added-or-deleted";

    [Theory(Skip = "TEMP")]
    [InlineData(TemplateLayout.YearWithMonthColumns, RowChangeAction.Added)]
    [InlineData(TemplateLayout.YearWithMonthColumns, RowChangeAction.Deleted)]
    [InlineData(TemplateLayout.PerMonthCopies, RowChangeAction.Added)]
    [InlineData(TemplateLayout.PerMonthCopies, RowChangeAction.Deleted)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task A_row_added_or_deleted_on_a_read_sheet_marks_the_month_until_it_is_undone(TemplateLayout layout, RowChangeAction action)
    {
        var world = await ArrangeAsync(layout: layout);
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);
        Assert.Empty(await MarkedAsync(world));

        await RowJournalAsync(world, source, 2, action, Now.AddMinutes(1));
        Assert.Equal([Period(2)], await MarkedAsync(world));

        // The same row goes again, or comes back: the sheet has the rows of the approval.
        await RowJournalAsync(
            world, source, 2, action == RowChangeAction.Added ? RowChangeAction.Deleted : RowChangeAction.Restored, Now.AddMinutes(2));
        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>What is written at the very moment of the approval belongs to it, its own transaction too; the next millisecond does not.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task A_row_changed_at_the_moment_of_the_approval_belongs_to_it(int milliseconds, bool marked)
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);

        await RowJournalAsync(world, source, 2, RowChangeAction.Deleted, Now.AddMilliseconds(milliseconds));

        Assert.Equal(marked ? [Period(2)] : [], await MarkedAsync(world));
    }

    /// <summary>"The results are out of date" is written into the same journal without a row: no row was changed.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task Entries_without_a_row_mark_nothing()
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);

        var minutes = 0;
        foreach (var origin in OutOfDateMarks.Origins)
        {
            await RowJournalAsync(world, source, 2, RowChangeAction.Restored, Now.AddMinutes(++minutes), row: 0, origin);
        }

        Assert.Empty(await MarkedAsync(world));

        // A migration writes the rows it added or removed under the same name as its entries without a row.
        await RowJournalAsync(world, source, 2, RowChangeAction.Added, Now.AddMinutes(++minutes), origin: CellChangeOrigins.VersionMigration);
        Assert.Equal([Period(2)], await MarkedAsync(world));
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task Rows_of_the_approved_sheet_of_a_sheet_nobody_reads_and_of_a_later_month_mark_nothing()
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        var unread = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);

        await RowJournalAsync(world, sheet: null, 2, RowChangeAction.Deleted, Now.AddMinutes(1));
        await RowJournalAsync(world, unread, 2, RowChangeAction.Deleted, Now.AddMinutes(2));
        await RowJournalAsync(world, source, 3, RowChangeAction.Added, Now.AddMinutes(3));

        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>January is approved and a row is added in February: marked only if the script of January may read February.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData("row.X[2]", true)]
    [InlineData("row.X[3]", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task A_row_of_a_later_month_marks_an_approved_one_only_if_it_may_read_it(string read, bool marked)
    {
        var world = await ArrangeReadingAsync(read);
        await ApproveAsync(world, 1);

        await RowJournalAsync(world, sheet: null, 2, RowChangeAction.Added, Now.AddMinutes(1));

        Assert.Equal(marked ? [Period(1)] : [], await MarkedAsync(world));
    }

    /// <summary>
    /// Up to 10,000 records are compared row by row: rows that were added and deleted again are no change. Above it the month is marked without a
    /// comparison, but only if the approved sheet reads the table: a mark too many, never silence.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(10_000, true, false)]
    [InlineData(10_002, true, true)]
    [InlineData(10_002, false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task Too_many_row_records_to_compare_mark_the_month_rather_than_stay_silent(int records, bool reads, bool marked)
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        var changed = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, reads ? changed : source);
        await ApproveAsync(world, 2);

        await UndoneRowsAsync(world, changed, month: 2, records);

        Assert.Equal(marked ? [Period(2)] : [], await MarkedAsync(world));
    }

    /// <summary>A change among as many records as are compared is found, wherever it is.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(-1)]
    [InlineData(600_000)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task One_deleted_row_among_9998_undone_records_marks_the_month(int milliseconds)
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);
        await UndoneRowsAsync(world, source, month: 2, records: 9_998);
        Assert.Empty(await MarkedAsync(world));

        await RowJournalAsync(world, source, 2, RowChangeAction.Deleted, Now.AddMinutes(1).AddMilliseconds(milliseconds));

        Assert.Equal([Period(2)], await MarkedAsync(world));
    }

    /// <summary>The month is returned and approved again: what was changed before belongs to the new approval, what comes later does not.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task A_month_approved_again_stands_for_the_rows_of_the_newest_approval()
    {
        var world = await ArrangeAsync();
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);
        await RowJournalAsync(world, source, 2, RowChangeAction.Deleted, Now.AddMinutes(1));
        Assert.Equal([Period(2)], await MarkedAsync(world));

        await ReturnAsync(world, Now.AddMinutes(2));
        Assert.Empty(await MarkedAsync(world));
        await ApproveAgainAsync(world, Now.AddMinutes(3));
        Assert.Empty(await MarkedAsync(world));

        await RowJournalAsync(world, source, 2, RowChangeAction.Added, Now.AddMinutes(4), row: 910_000_000);
        Assert.Equal([Period(2)], await MarkedAsync(world));
    }

    /// <summary>
    /// The price of the mark for a document with 10,000 row changes since the approval, in logical reads of the whole answer: all of them are
    /// compared, in one month or in five. That is also what one more added row costs. The next answer comes from the kept one.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedRows)]
    public async Task The_price_of_ten_thousand_row_changes_has_a_ceiling()
    {
        var measured = new List<string>();
        foreach (var months in new[] { 1, 5 })
        {
            var world = await ArrangeAsync();
            var source = await AddSheetAsync(world);
            await ReadOtherSheetAsync(world, source);
            await ApproveAsync(world, 3);
            using var none = new CountingCache();
            var (emptyFirst, emptyNext) = await SessionReadsAsync(world, none);
            for (var month = 1; month <= months; month++)
            {
                await UndoneRowsAsync(world, source, month, 10_000 / months);
            }

            using var cache = new CountingCache();
            var (first, next) = await SessionReadsAsync(world, cache);
            Assert.Equal(1, cache.Kept);
            var text = $"10,000 row changes in {months} month(s): first answer {first} reads, kept answer {next}; without changes {emptyFirst} and {emptyNext}";
            output.WriteLine(text);
            measured.Add(text);
            Assert.True(next <= emptyNext + 400, text);
            Assert.True(first <= 200_000, text);
        }

        Assert.Equal(2, measured.Count);
    }

    /// <summary>One record of the row journal; without a sheet it is of the table of the approved one.</summary>
    private static async Task RowJournalAsync(
        World world, OtherSheet? sheet, int month, RowChangeAction action, DateTime at, long? row = null, string origin = CellChangeOrigins.UserEdit,
        string? rowKey = null)
    {
        var id = row ?? sheet?.Rows[month] ?? world.Rows[month];
        var key = rowKey ?? (id == 0 ? string.Empty : "r" + id.ToString(CultureInfo.InvariantCulture));
        var (code, kind) = (sheet?.TableCode ?? world.TableCode, (byte)action);
        await using var db = world.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             SELECT {at}, {world.Doc.DocumentId}, {Period(month)}, 1, t.Id, {id}, {key},
                    {kind}, 7, {origin}
               FROM cfg.TableDef AS t WHERE t.Code = {code}
             """));
    }

    /// <summary>Half as many rows as records, each added and then deleted again: the sheet has the rows it had.</summary>
    private static async Task UndoneRowsAsync(World world, OtherSheet sheet, int month, int records)
    {
        await using var db = world.Builder.CreateContext();
        db.Database.SetCommandTimeout(120);
        var start = Now.AddMinutes(1);
        Assert.Equal(records, await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             SELECT TOP ({records}) DATEADD(millisecond, n.N, CONVERT(datetime2(3), {start})), {world.Doc.DocumentId}, {Period(month)}, 1, t.Id,
                    900000000 + n.N / 2, CONCAT(N'u', n.N / 2), 1 + n.N % 2, 7, N'Import'
               FROM cfg.TableDef AS t
              CROSS JOIN (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS N
                            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
              WHERE t.Code = {sheet.TableCode}
              ORDER BY n.N
             """));
    }

    private static async Task ReturnAsync(World world, DateTime at)
    {
        await using var db = world.Builder.CreateContext();
        var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == world.Doc.SheetDefId);
        state.Reopen(6, "correction", at);
        await db.SaveChangesAsync();
    }

    private static async Task ApproveAgainAsync(World world, DateTime at)
    {
        await using var db = world.Builder.CreateContext();
        var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == world.Doc.SheetDefId);
        state.Submit(5, at);
        state.Approve(6, at);
        await db.SaveChangesAsync();
    }
}
