using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F130: the calculations after an approval replace the one the approved number is known from.</summary>
public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>
    /// Only February is approved. The document is two hours old, the registry changed after that, the calculation of the approved number an hour ago.
    /// Everything is calculated again, then October is typed: the number was made with the present registry, so it follows October, however many
    /// calculations came after the approval. If the registry changed after that calculation, the approver saw an older number, and it stays.
    /// </summary>
    /// <param name="calculations">Calculations of everything after the approval.</param>
    /// <param name="januaryAgain">
    /// January is submitted after the approval of February; otherwise never. Its number goes from 10 to 12 after that submission, and who approves
    /// January is told so.
    /// </param>
    /// <param name="registryMinutes">When the registry changed: minutes before now.</param>
    /// <param name="expected">What January shows in the end.</param>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F130")]
    [InlineData(0, false, 90, 12)]
    [InlineData(2, false, 90, 12)]
    [InlineData(2, true, 90, 12)]
    [InlineData(2, false, 30, 10)]
    public Task A_number_follows_an_open_month_however_often_it_was_calculated_after_the_approval(
        int calculations, bool januaryAgain, int registryMinutes, int expected)
        => OnSharedNumberAsync(
            [2], total: true, expected, registry: true,
            async (s, app, client, page) =>
            {
                await using (var db = s.Builder.CreateContext())
                {
                    var now = DateTime.UtcNow;
                    var (created, calculated, changed) = (now.AddMinutes(-120), now.AddMinutes(-60), now.AddMinutes(-registryMinutes));
                    await db.Database.ExecuteSqlAsync($"UPDATE doc.Document SET CreatedAt = {created} WHERE Id = {s.Doc.DocumentId}").ConfigureAwait(false);
                    Assert.True(
                        await db.Database.ExecuteSqlAsync($"""
                            UPDATE calc.CalculationRun
                               SET StartedAt = {calculated}, FinishedAt = {calculated}, FullAsOfUtc = IIF(FullAsOfUtc IS NULL, NULL, {calculated})
                             WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Jan} AND Status = N'Current'
                            """).ConfigureAwait(false) == 1,
                        "Set-up: January has a calculation from before the approval.");
                    var (_, registry, _) = await RegistryOfAsync(db, s).ConfigureAwait(false);
                    await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DataChangedAt = {changed} WHERE Id = {registry}").ConfigureAwait(false);
                    if (januaryAgain)
                    {
                        var january = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, Jan);
                        january.Submit(userId: 1, now);
                        db.ApprovalStates.Add(january);
                        await db.SaveChangesAsync().ConfigureAwait(false);
                    }
                }

                for (var i = 0; i < calculations; i++)
                {
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                }

                await TypeAsync(app, client, page, ("M10", "7")).ConfigureAwait(false);
            },
            factor: true, changedAfterSubmission: januaryAgain);
}
