// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumberAgain.cs
using System.Net;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>fx-shared-number-of-approved-months: the year is approved a second time, after a calculation that left it out.</summary>
public sealed partial class MonthMirrorSharedNumberWaysTests
{
    /// <summary>
    /// The number is (January + October) * a factor of a registry: 10, and the whole year is approved with it. The registry makes the factor 2, and
    /// everything is calculated: the approved sheet is left out. Then all months go back to work and are approved again; January is submitted like in the
    /// product, so it is calculated and approved with 20. A move to a version with the same formula leaves the 20. October goes back to work and
    /// becomes 7: the factor is the approved one now, so the number is 24.
    /// </summary>
    /// <param name="moved">Whether the document moves to the next version.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_year_that_is_approved_again_goes_by_the_new_approval(bool moved)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                [],
                async (s, app, client, page) =>
                {
                    int[] year = [.. Enumerable.Range(1, 12)];
                    await TypeAsync(app, client, page, ("M1", "5"), ("M10", "5")).ConfigureAwait(false);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                    await ExpectNumberAsync("the first calculation", 10m).ConfigureAwait(false);
                    foreach (var month in year)
                    {
                        await ApproveNowAsync(s, month).ConfigureAwait(false);
                    }

                    await AddEntryAsync(s, app, client).ConfigureAwait(false);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                    await ExpectNumberAsync("a calculation that left the approved sheet out", 10m).ConfigureAwait(false);

                    foreach (var month in year)
                    {
                        await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, month)).ConfigureAwait(false);
                    }

                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                    await SubmitJanuaryAsync(client, s, s.Doc.SheetDefId).ConfigureAwait(false);
                    await ExpectAsync(
                        app, HttpStatusCode.NoContent,
                        WorkflowStepAsync(client, s, "approve", new { sheetDefId = s.Doc.SheetDefId, periodKey = Jan, approved = true })).ConfigureAwait(false);
                    foreach (var month in year.Skip(1))
                    {
                        await ApproveAgainNowAsync(s, month).ConfigureAwait(false);
                    }

                    // The registry changed long before the second approval: nobody waits here for the minutes a submission may have taken.
                    await using (var db = s.Builder.CreateContext())
                    {
                        var (_, registry, _) = await RegistryOfAsync(db, s).ConfigureAwait(false);
                        await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DataChangedAt = DATEADD(MINUTE, -30, DataChangedAt) WHERE Id = {registry}")
                            .ConfigureAwait(false);
                    }

                    await ExpectNumberAsync("the second approval", 20m).ConfigureAwait(false);
                    var now = s;
                    if (moved)
                    {
                        var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(false);
                        Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {answer} {app.ErrorsText}");
                        await ExpectNumberAsync("the move", 20m).ConfigureAwait(false);
                        await using var db = s.Builder.CreateContext();
                        var sheet = await db.SheetDefs.Where(x => x.TemplateVersionId == target && x.Code == s.Doc.SheetCode)
                            .Select(x => x.Id).SingleAsync().ConfigureAwait(false);
                        now = s with { Doc = s.Doc with { SheetDefId = sheet } };
                    }

                    await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, now, 10)).ConfigureAwait(false);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                    await ExpectNumberAsync("the return of October", 20m).ConfigureAwait(false);
                    await TypeAsync(app, client, page, ("M10", "7")).ConfigureAwait(false);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                    await ExpectNumberAsync("the edit of October", 24m).ConfigureAwait(false);
                    Assert.Empty(await EntriesAsync(client, now, SharedNumber).ConfigureAwait(false));

                    async Task ExpectNumberAsync(string after, decimal expected)
                    {
                        var shown = await SharedAsync(client, page).ConfigureAwait(false);
                        output.WriteLine($"SHARED-FACT after {after}: {shown}");
                        Assert.True(shown == expected, $"After {after}: {shown}, expected {expected}. {await StateAsync(s).ConfigureAwait(false)}");
                    }
                },
                beforeStart: async s =>
                {
                    await AddYearFormulaAsync(s, SharedNumber, readsRegistry: true, monthFormula: false, source: "M10").ConfigureAwait(false);
                    await using (var db = s.Builder.CreateContext())
                    {
                        var registry = await RegistryOfAsync(db, s).ConfigureAwait(false);
                        var text = $"([{s.ColumnCodes["M1"]}] + [{s.ColumnCodes["M10"]}]) * (1 + REGCOUNT('{registry.Code}', 1 = 1))";
                        (target, user) = await NextVersionAsync(
                            s, [], "5", "5", 5m,
                            both: async (version, id) =>
                            {
                                await SetFormulaAsync(version, s, id, SharedNumber, text, [new("M1"), new("M10")]).ConfigureAwait(false);
                                if (id != s.Doc.TemplateVersionId)
                                {
                                    var formula = await (
                                        from f in version.FormulaDefs
                                        join c in version.ColumnDefs on f.ColumnDefId equals c.Id
                                        join t in version.TableDefs on c.TableDefId equals t.Id
                                        join x in version.SheetDefs on t.SheetDefId equals x.Id
                                        where x.TemplateVersionId == id && c.Code == SharedNumber
                                        select f.Id).SingleAsync().ConfigureAwait(false);
                                    if (!await version.RegistryUses.AnyAsync(u => u.SourceKind == RegistryUse.TemplateFormulaSource && u.SourceId == formula).ConfigureAwait(false))
                                    {
                                        version.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula, registry.RegistryId, null));
                                    }
                                }
                            }).ConfigureAwait(false);
                        await db.Database.ExecuteSqlAsync($"""
                            UPDATE doc.Document SET CreatedAt = DATEADD(HOUR, -2, CreatedAt) WHERE Id = {s.Doc.DocumentId};
                            UPDATE cfg.RegistryDef SET DataChangedAt = DATEADD(HOUR, -1, SYSUTCDATETIME()) WHERE Id = {registry.RegistryId};
                            """).ConfigureAwait(false);
                        var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
                            .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
                        db.RolePermissions.AddRange(
                            new RolePermission(role, "Registry.View"), new RolePermission(role, "Registry.EditData"),
                            new RolePermission(role, "Calculation.Recalculate"));
                        await db.SaveChangesAsync().ConfigureAwait(false);
                    }
                }).ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }
}
