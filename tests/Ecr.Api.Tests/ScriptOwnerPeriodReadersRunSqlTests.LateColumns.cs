// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.LateColumns.cs
using Ecr.Application.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>
/// fx-common-column-added-mid-year: the template got a column after approvals, and a script of another sheet reads it. Whether a value typed into it
/// concerns the approved month of the reader depends on the approval of the reader, not on that of the sheet with the column.
/// </content>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>State of February of the sheet that got the column.</summary>
    public enum ColumnSheet
    {
        /// <summary>Not approved.</summary>
        Open,

        /// <summary>Approved before the column came.</summary>
        Approved,

        /// <summary>The same, but the approval does not say when.</summary>
        ApprovedAtUnknownMoment,
    }

    /// <summary>
    /// February of the reader is approved, a value of February in the column of the other sheet changes. The month is out of date unless its approval
    /// is older than the column: by its own pair, or because it is no later than an approval that has one. What cannot be told counts as a change.
    /// </summary>
    /// <param name="what">The case.</param>
    /// <param name="readerHasPair">The move found the approval of the reader and wrote that it does not have the column.</param>
    /// <param name="readerSeconds">When the reader was approved; the sheet with the column is approved at second 1.</param>
    /// <param name="columnSheet">Whether the sheet with the column is approved too; then its approval does not have the column.</param>
    /// <param name="calculatedAgain">An administrator calculated the month of the reader after both approvals.</param>
    /// <param name="marked">February of the reader is out of date.</param>
    [Theory(Skip = "TEMP")]
    [InlineData("the reader does not have the column, its sheet is open", true, 0, ColumnSheet.Open, false, false)]
    [InlineData("neither approval has the column", true, 0, ColumnSheet.Approved, false, false)]
    [InlineData("the reader was approved after the column came", false, 2, ColumnSheet.Approved, false, true)]
    [InlineData("the reader was approved before the sheet with the column", false, 0, ColumnSheet.Approved, false, false)]
    [InlineData("both were approved in one moment", false, 1, ColumnSheet.Approved, false, false)]
    [InlineData("nothing says that the column is newer", false, 0, ColumnSheet.Open, false, true)]
    [InlineData("the moment of the other approval is not known", false, 0, ColumnSheet.ApprovedAtUnknownMoment, false, true)]
    [InlineData("the reader was calculated again after both approvals", false, 0, ColumnSheet.Approved, true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    public async Task A_late_column_of_another_sheet_is_judged_by_the_approval_of_the_reader(
        string what, bool readerHasPair, int readerSeconds, ColumnSheet columnSheet, bool calculatedAgain, bool marked)
    {
        var world = await ArrangeAsync(layout: TemplateLayout.YearWithMonthColumns);
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2, Now.AddSeconds(readerSeconds));
        if (readerHasPair)
        {
            await WithoutColumnAsync(world, world.Doc.SheetDefId, source.ColumnDefId);
        }

        if (columnSheet != ColumnSheet.Open)
        {
            await ApproveOtherAsync(world, source, 2);
            await WithoutColumnAsync(world, source.SheetDefId, source.ColumnDefId);
        }

        await using (var db = world.Builder.CreateContext())
        {
            if (columnSheet == ColumnSheet.ApprovedAtUnknownMoment)
            {
                await db.ApprovalStates
                    .Where(a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == source.SheetDefId)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.ApprovedAt, (DateTime?)null));
            }

            if (calculatedAgain)
            {
                var correlation = RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, Period(2));
                await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, ChangedByUserId, CorrelationId)
                     VALUES ({Now.AddSeconds(10)}, 0, {RecalculationSkips.AuditEntityType}, {world.Doc.SheetDefId}, 0,
                             {RecalculationSkips.AuditRecalculatedApproved}, 7, {correlation})
                     """);
            }
        }

        Assert.Empty(await MarkedAsync(world));
        await JournalOtherAsync(world, source, month: 2, "700", "900", minutes: 1);

        var months = await MarkedAsync(world);
        Assert.True(
            months.SequenceEqual(marked ? new[] { Period(2) } : []),
            $"{what}: February is {(marked ? "" : "not ")}out of date, marked: {(months.Length == 0 ? "none" : string.Join(", ", months))}");
    }

    /// <summary>What the move to a new version writes for an approval of February that is older than the column.</summary>
    private static async Task WithoutColumnAsync(World world, int sheetDefId, int columnDefId)
    {
        await using var db = world.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
             SELECT Id, {columnDefId} FROM wf.ApprovalState
              WHERE DocumentId = {world.Doc.DocumentId} AND SheetDefId = {sheetDefId} AND PeriodKey = {Period(2)} AND Status = 2
             """));
    }
}
