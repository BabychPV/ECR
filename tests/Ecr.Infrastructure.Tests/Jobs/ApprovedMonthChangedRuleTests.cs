// tests/Ecr.Infrastructure.Tests/Jobs/ApprovedMonthChangedRuleTests.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-integration-approved-month: the nightly check shows a write into an approved month made after the approval, whatever made it.
/// What the rules allow is not a finding: a write before the approval, a month returned to work, a row added to a year sheet
/// after the approval, and a person's edit of a shared value of a year sheet that no approved month depends on.
/// </summary>
/// <remarks>
/// Mutation proof (run locally, not committed): in the rule text drop the condition on late rows, <c>Status = 2</c>, the copy
/// condition or the branch of shared values - a case below goes red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-integration-approved-month")]
public sealed class ApprovedMonthChangedRuleTests(SqlServerFixture sql)
{
    private const string Rule = "APPROVED_MONTH_CHANGED";

    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly DateTime Approved = Now.AddHours(-5);
    private static readonly DateTime Before = Now.AddHours(-6);
    private static readonly DateTime After = Now.AddHours(-2);

    [Theory]
    [InlineData("UserEdit")]
    [InlineData("Import")]
    [InlineData("Integration")]
    [InlineData("Permit")]
    [InlineData("Recalculation")]
    public async Task A_value_written_after_the_approval_is_reported_whatever_wrote_it(string origin)
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        await ApproveAsync(world, world.Period);
        await CellAsync(world, origin, After);

        var finding = Assert.Single(await FindingsAsync(world));

        Assert.Equal("wf.ApprovalState", finding.EntityType);
        Assert.Equal(world.Period, finding.PeriodKey);
        Assert.Contains(origin, finding.Message, StringComparison.Ordinal);

        // Who changed what: the row, the column and the name of the author.
        await using var db = sql.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.Id == world.Doc.ColumnDefIds[0]).Select(c => c.Code).SingleAsync();
        var author = await db.Users.Where(u => u.Id == 1).Select(u => u.DisplayName).SingleAsync();
        Assert.Contains($"{world.RowKeys[0]}:{column}, {author}", finding.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("returned")]
    [InlineData("sameValue")]
    [InlineData("calcMark")]
    [InlineData("noWorkflow")]
    public async Task What_did_not_change_an_approved_month_is_not_reported(string scenario)
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        await ApproveAsync(world, world.Period);
        await CellAsync(
            world, scenario == "calcMark" ? "CalcError" : "UserEdit", scenario == "before" ? Before : After,
            newValue: scenario == "sameValue" ? "1" : "2");
        if (scenario == "returned")
        {
            await world.ExecuteAsync($"UPDATE wf.ApprovalState SET Status = 3 WHERE DocumentId = {world.Doc.DocumentId};");
        }
        else if (scenario == "noWorkflow")
        {
            await world.ExecuteAsync($"UPDATE cfg.TemplateVersion SET WorkflowMode = 1 WHERE Id = {world.Doc.TemplateVersionId};");
        }

        Assert.Empty(await FindingsAsync(world));
    }

    [Theory]
    [InlineData(1, false, 1)]
    [InlineData(2, false, 1)]
    [InlineData(1, true, 0)]
    [InlineData(2, true, 1)]
    public async Task A_row_added_or_deleted_after_the_approval_is_reported_but_a_year_sheet_may_get_rows(int action, bool year, int expected)
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        await ApproveAsync(world, world.Period);
        await LayoutAsync(world, year);
        await RowAsync(world, action, After);

        Assert.Equal(expected, (await FindingsAsync(world)).Count);
    }

    /// <summary>A late row of a year sheet stays open: its own values and its removal are not a finding.</summary>
    [Fact]
    public async Task A_late_row_of_a_year_sheet_and_what_happens_to_it_is_not_reported()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        await ApproveAsync(world, world.Period);
        await LayoutAsync(world, year: true);
        await RowAsync(world, 1, After);
        await CellAsync(world, "Integration", After.AddMinutes(1));
        await RowAsync(world, 2, After.AddMinutes(2));

        Assert.Empty(await FindingsAsync(world));
    }

    /// <summary>The value of a year sheet lies in the anchor month and belongs to every month: a later approved month counts too.</summary>
    [Theory]
    [InlineData("Integration", 1)]
    [InlineData("UserEdit", 0)]
    public async Task A_shared_value_of_a_year_sheet_is_reported_for_a_later_approved_month_when_a_source_wrote_it(string origin, int expected)
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        await LayoutAsync(world, year: true);
        await ApproveAsync(world, world.Period + 4);
        await ApproveAsync(world, world.Period + 100);
        await CellAsync(world, origin, After);

        var findings = await FindingsAsync(world);

        Assert.Equal(expected, findings.Count);
        Assert.All(findings, f => Assert.Equal(world.Period + 4, f.PeriodKey));
    }

    /// <summary>A month column of a year sheet belongs to its own month only, and there nobody may change it.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(4, 0)]
    public async Task A_month_value_of_a_year_sheet_is_reported_for_its_own_month_only(int approvedLater, int expected)
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        await LayoutAsync(world, year: true);
        await world.ExecuteAsync($"UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = 1 WHERE Id = {world.Doc.ColumnDefIds[0]};");
        await ApproveAsync(world, world.Period + approvedLater);
        await CellAsync(world, "Integration", After);

        Assert.Equal(expected, (await FindingsAsync(world)).Count);
    }

    [Fact]
    public async Task A_write_past_the_journal_is_seen_by_the_time_of_the_row()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        await ApproveAsync(world, world.Period);
        await world.ExecuteAsync(
            $"UPDATE doc.TableRow SET ModifiedAt = '{Sql(After)}' WHERE PeriodKey = {world.Period} AND Id = {world.Doc.RowIds[0]};");

        Assert.Single(await FindingsAsync(world));
    }

    /// <summary>The approval of the original says nothing about a copy of the sheet.</summary>
    [Fact]
    public async Task A_change_on_the_original_is_not_reported_for_an_approved_copy()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        long copyId;
        await using (var db = sql.CreateContext())
        {
            (await db.SheetDefs.SingleAsync(x => x.Id == world.Doc.SheetDefId)).SetCopyable(true);
            db.DocumentSheets.Add(new DocumentSheet(world.Doc.DocumentId, world.Doc.SheetDefId));
            await db.SaveChangesAsync();
            copyId = (await new DocumentSheetCopyStore(db)
                .AddCopyAsync(world.Doc.DocumentId, world.Doc.SheetDefId, CancellationToken.None)).SheetCopyId;
        }

        await ApproveAsync(world, world.Period, copyId);
        await CellAsync(world, "UserEdit", After);

        Assert.Empty(await FindingsAsync(world));
    }

    private static string Sql(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<List<CalcFinding>> FindingsAsync(DataIntegrityWorld world)
        => [.. (await world.FindingsAsync(Now)).Where(f => f.RuleCode == Rule)];

    /// <summary>An approval five hours ago; the rows of the world are older than it.</summary>
    private static Task ApproveAsync(DataIntegrityWorld world, int period, long? copyId = null)
        => world.ExecuteAsync($"""
            UPDATE doc.TableRow SET ModifiedAt = '{Sql(Before)}' WHERE PeriodKey = {world.Period} AND TableInstanceId = {world.Doc.TableInstanceId};
            INSERT wf.ApprovalState (DocumentId, SheetDefId, SheetCopyId, PeriodKey, Status, SubmittedAt, SubmittedByUserId, ApprovedAt, ApprovedByUserId)
            SELECT {world.Doc.DocumentId}, {world.Doc.SheetDefId}, {copyId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}, {period}, 2, '{Sql(Before)}', 1, '{Sql(Approved)}', 1;
            """);

    private static Task LayoutAsync(DataIntegrityWorld world, bool year)
        => world.ExecuteAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(byte)(year ? TemplateLayout.YearWithMonthColumns : TemplateLayout.PerMonthCopies)} WHERE Id = {world.Doc.TemplateVersionId};");

    private static Task CellAsync(DataIntegrityWorld world, string origin, DateTime at, string newValue = "2")
        => world.ExecuteAsync($"""
            INSERT aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            VALUES ('{Sql(at)}', {world.Period}, {world.Doc.DocumentId}, {world.Doc.RowIds[0]}, N'{world.RowKeys[0]}',
                    {world.Doc.ColumnDefIds[0]}, N'1', N'{newValue}', 1, N'{origin}');
            """);

    private static Task RowAsync(DataIntegrityWorld world, int action, DateTime at)
        => world.ExecuteAsync($"""
            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            VALUES ('{Sql(at)}', {world.Doc.DocumentId}, {world.Period}, {world.Doc.TableInstanceId}, {world.Doc.TableDefId},
                    {world.Doc.RowIds[0]}, N'{world.RowKeys[0]}', {action}, 1, N'Integration');
            """);
}
