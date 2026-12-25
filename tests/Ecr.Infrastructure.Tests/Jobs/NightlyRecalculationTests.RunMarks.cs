// tests/Ecr.Infrastructure.Tests/Jobs/NightlyRecalculationTests.RunMarks.cs
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-run-marks-no-input: a night writes marks "a number this month reads changed in another month" itself, and calculates the marked months
/// after that. The next night has nothing to do; a mark that no run has taken away is still work for the night.
/// </summary>
public sealed partial class NightlyRecalculationTests
{
    /// <summary>
    /// January changes a number, February is marked and calculated a second later, as the steps of a chain are. With numbers of an approved sheet
    /// taken over (<paramref name="carried"/>) the moment of the inputs is old, but the run has calculated every open sheet all the same.
    /// </summary>
    [Theory]
    [InlineData(false, 120)]
    [InlineData(true, 145)]
    [Trait("Requirement", "fx-run-marks-no-input")]
    public async Task A_night_that_wrote_marks_causes_no_recalculation_the_night_after(bool carried, int slot)
    {
        var arranged = await ArrangeAsync();
        var night = QuietSlot.AddDays(slot);
        await RunMonthAsync(arranged, January, night);
        await MarkOfRunAsync(arranged, February, night.AddSeconds(1));
        await RunMonthAsync(arranged, February, night.AddSeconds(2));
        if (carried)
        {
            await using var db = arranged.Builder.CreateContext();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET InputsAsOfUtc = {night.AddDays(-20)} WHERE DocumentId = {arranged.Document.DocumentId}");
        }

        var next = await NightlyAsync(arranged, night.AddDays(1));

        Assert.Empty(Reasons(next.Details));
        Assert.Empty(next.Children);
        Assert.Equal(1, next.Details.GetProperty("skippedUnchanged").GetInt32());
    }

    /// <summary>
    /// Controls, green before the repair: the mark came after the last run of its month, or that run was one of another sheet. The night calculates
    /// the document.
    /// </summary>
    [Theory]
    [InlineData(false, 150)]
    [InlineData(true, 160)]
    [Trait("Requirement", "fx-run-marks-no-input")]
    public async Task A_mark_that_no_run_took_away_wakes_the_document(bool otherSheetSince, int slot)
    {
        var arranged = await ArrangeAsync();
        var night = QuietSlot.AddDays(slot);
        await RunMonthAsync(arranged, February, night);
        await RunMonthAsync(arranged, January, night.AddSeconds(1));
        await MarkOfRunAsync(arranged, February, night.AddSeconds(2));
        if (otherSheetSince)
        {
            await RunMonthAsync(arranged, February, night.AddSeconds(3));
            await using var db = arranged.Builder.CreateContext();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE calc.CalculationRun
                   SET InputsAsOfUtc = {night}, ModulesProfileJson = JSON_MODIFY(ISNULL(ModulesProfileJson, NCHAR(123) + NCHAR(125)), '$.inputsScope', N'sheet:0')
                 WHERE DocumentId = {arranged.Document.DocumentId} AND PeriodKey = {February.Value} AND Status = {CalculationRun.CurrentStatus}
                """));
        }

        var next = await NightlyAsync(arranged, night.AddDays(1));

        Assert.Equal(arranged.Document.DocumentId, Assert.Single(next.Children).DocumentId);
        Assert.Equal("cellEdits", Assert.Single(Reasons(next.Details)).Key);
    }

    private static async Task RunMonthAsync(Arranged arranged, PeriodKey month, DateTime at)
        => await RunChildrenAsync(
            arranged, [new RecalculationRequest(arranged.Document.ProjectId, arranged.Document.DocumentId, month.Value, null)], at);

    private static async Task MarkOfRunAsync(Arranged arranged, PeriodKey month, DateTime at)
    {
        var d = arranged.Document;
        await using var db = arranged.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                                       ChangedByUserId, Origin)
            VALUES ({at}, {d.DocumentId}, {month.Value}, {d.TableInstanceId}, {d.TableDefId}, 0, N'', 3, 0, {CellChangeOrigins.ReadByOtherMonth})
            """);
    }
}
