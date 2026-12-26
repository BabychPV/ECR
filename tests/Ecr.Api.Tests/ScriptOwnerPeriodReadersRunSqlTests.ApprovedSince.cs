using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The numbers of an approved month hold what was entered up to the start of their calculation, and the approval writes that moment down. What people
/// change counts from there: such a change may have taken its moment before the approval and its commit after it. What a calculation writes counts from
/// the approval: that has judged every calculation there was.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string ApprovedSince = "approved-while-the-input-is-saved";

    /// <summary>
    /// March is calculated at 9:00 and approved at 9:20. Its calculation wrote more cells of February than are looked at, one of them with another
    /// number, and none of that is a change after it. A value typed at 9:15 is: the approval did not see it.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(CellChangeOrigins.Recalculation)]
    [InlineData(CellChangeOrigins.CalcError)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedSince)]
    public async Task What_the_calculation_before_the_approval_wrote_marks_nothing_and_hides_nothing(string origin)
    {
        var world = await ArrangeAsync();
        await RecordReadsAsync(world);
        await UnchangedRecordsAsync(world, from: 0, count: ApprovedReadsMark.WindowRows + 100, world.Doc.DocumentId, origin);
        await CalculatedRecordAsync(world, "10", "12", minutes: 2);
        await ApproveAsync(world, 3, Now.AddMinutes(20));
        await CalculatedAtAsync(world, 3, Now, Now.AddMinutes(20));
        Assert.Empty(await MarkedAsync(world));

        await JournalAsync(world, month: 2, "12", "13", minutes: 15);
        Assert.Equal([Period(3)], await MarkedAsync(world));

        // Put back, also after the approval, it is no change.
        await JournalAsync(world, month: 2, "13", "12", minutes: 25);
        Assert.Empty(await MarkedAsync(world));

        // A later calculation is one.
        await CalculatedRecordAsync(world, "12", "14", minutes: 30);
        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>
    /// More records of people than are looked at, all from before the approval and none a change: the month is not named for their number. The same
    /// number of them after the approval names it, as before.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(20, false)]
    [InlineData(0, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedSince)]
    public async Task Too_many_records_name_a_month_only_when_they_came_after_the_approval(int approvedAt, bool named)
    {
        var world = await ArrangeAsync();
        await RecordReadsAsync(world);
        await UnchangedRecordsAsync(world, from: 0, count: ApprovedReadsMark.WindowRows + 100, world.Doc.DocumentId);
        await ApproveAsync(world, 3, Now.AddMinutes(approvedAt));

        // Not before 9:00: that is when the methodologies are published, and a version published after the calculation names the month by itself.
        await CalculatedAtAsync(world, 3, Now, Now.AddMinutes(approvedAt));

        Assert.Equal(named ? [Period(3)] : [], await MarkedAsync(world));
    }

    /// <summary>The moment belongs to one approval: March was returned and approved again, and the record of the first approval says nothing of the second.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedSince)]
    public async Task The_moment_of_an_older_approval_is_not_the_one_of_this()
    {
        var world = await ArrangeAsync();
        await RecordReadsAsync(world);
        await ApproveAsync(world, 3, Now.AddMinutes(20));
        await CalculatedAtAsync(world, 3, Now, Now.AddMinutes(10));
        await JournalAsync(world, month: 2, "10", "11", minutes: 15);
        Assert.Empty(await MarkedAsync(world));

        await CalculatedAtAsync(world, 3, Now.AddMinutes(12), Now.AddMinutes(20));
        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>A cell of February that a calculation wrote.</summary>
    private static async Task CalculatedRecordAsync(World world, string before, string after, int minutes)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             VALUES ({Now.AddMinutes(minutes)}, {Period(2)}, {world.Doc.DocumentId}, {world.Rows[2]}, N'r', {world.InputColumns[2]}, {before}, {after}, 0,
                     {CellChangeOrigins.Recalculation})
             """);
    }

    /// <summary>What the handler of an approval writes down: when the numbers of the month were calculated. In plain words, as it lies in the journal.</summary>
    private static async Task CalculatedAtAsync(World world, int month, DateTime calculated, DateTime approved)
    {
        await using var db = world.Builder.CreateContext();
        var id = await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == world.Doc.DocumentId && a.SheetDefId == world.Doc.SheetDefId && a.PeriodKey == Period(month))
            .Select(a => a.Id)
            .SingleAsync();
        var json = "{\"since\":\"" + calculated.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture) + "\"}";
        var key = string.Create(CultureInfo.InvariantCulture, $"sheet-approval:{id}");
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId, CorrelationId)
             VALUES ({approved}, {world.Doc.TemplateVersionId}, N'SheetRecalc', {world.Doc.SheetDefId}, 0, N'ApprovedNumbers', {json}, 6, {key})
             """);
    }
}
