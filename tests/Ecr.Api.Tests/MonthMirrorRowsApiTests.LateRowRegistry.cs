// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.LateRowRegistry.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorLateRowsTests
{
    /// <summary>
    /// A row added after the approval of January gets a number of the year from a formula that reads a registry, and the registry changes. The number
    /// is kept in January and the page of the year shows it, so the late row counts for the mark (<c>StaleFormulaRegistries.EditOnly</c>): it has the
    /// only calculated number here, and without it nobody would be told. A recalculation takes the mark away although January stays approved.
    /// </summary>
    /// <param name="added">The row is added; without it no number was made of the registry, and there is nothing to mark.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_registry_change_is_shown_for_the_number_of_a_row_added_after_the_approval_of_january(bool added)
        => OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                if (added)
                {
                    var answer = await ExpectAsync(
                        app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4"))).ConfigureAwait(true);
                    await ExpectNumberAsync(s, app, client, page, "YF", "LATER", 8m, answer).ConfigureAwait(true);
                }

                var numbers = await CalculatedAsync(s, "YF").ConfigureAwait(true);
                Assert.Equal(added ? ["LATER"] : [], numbers.Select(n => n.Row));

                await ChangeRegistryOfAsync(s, "YF").ConfigureAwait(true);

                Assert.Equal(added ? [Jan] : [], await StaleMonthsAsync(client, s).ConfigureAwait(true));
                if (added)
                {
                    await ExpectAsync(
                        app, HttpStatusCode.Accepted,
                        WorkflowStepAsync(client, s, "recalculate", new { periodKey = Jan, sheetDefId = (int?)null, full = true })).ConfigureAwait(true);
                    await UntilAsync(async () => (await StaleMonthsAsync(client, s).ConfigureAwait(false)).Count == 0).ConfigureAwait(true);
                    Assert.True(
                        (await StaleMonthsAsync(client, s).ConfigureAwait(true)).Count == 0, await StateAsync(s).ConfigureAwait(true) + app.ErrorsText);
                }
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: true, monthFormula: false).ConfigureAwait(false);
                await MayRecalculateAsync(s).ConfigureAwait(false);
            });

    /// <summary>
    /// The first recalculation of January leaves the numbers it was approved with, and calculates those of the rows added later. January stays marked exactly
    /// when a number is left that was made from the registry as it was before.
    /// </summary>
    /// <param name="old">January was approved with a number of the formula.</param>
    /// <param name="late">A row was added after the approval.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task The_first_recalculation_leaves_an_approved_january_marked_for_its_old_numbers_only(bool old, bool late)
        => OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                if (late)
                {
                    var answer = await ExpectAsync(
                        app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4"))).ConfigureAwait(true);
                    await ExpectNumberAsync(s, app, client, page, "YF", "LATER", 8m, answer).ConfigureAwait(true);
                }

                await ChangeRegistryOfAsync(s, "YF").ConfigureAwait(true);
                Assert.Equal([Jan], await StaleMonthsAsync(client, s).ConfigureAwait(true));

                await ExpectAsync(
                    app, HttpStatusCode.Accepted,
                    WorkflowStepAsync(client, s, "recalculate", new { periodKey = Jan, sheetDefId = (int?)null, full = true })).ConfigureAwait(true);
                await UntilAsync(async () =>
                {
                    await using var db = s.Builder.CreateContext();
                    return await db.CalculationRuns.AnyAsync(
                        r => r.DocumentId == s.Doc.DocumentId && r.PeriodKey == Jan && r.Status == "Current").ConfigureAwait(false);
                }).ConfigureAwait(true);

                Assert.Equal(old ? [Jan] : [], await StaleMonthsAsync(client, s).ConfigureAwait(true));
                Assert.Equal(
                    new[] { late ? "LATER 8" : null, old ? $"{s.RowKey} 77" : null }.OfType<string>().Order(StringComparer.Ordinal),
                    (await CalculatedAsync(s, "YF").ConfigureAwait(true)).Where(n => n.Value is not null)
                        .Select(n => FormattableString.Invariant($"{n.Row} {n.Value:0.##}")).Order(StringComparer.Ordinal));
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: true, monthFormula: false).ConfigureAwait(false);
                await MayRecalculateAsync(s).ConfigureAwait(false);
                if (old)
                {
                    await using var db = s.Builder.CreateContext();
                    var column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == "YF").Select(c => c.Id).SingleAsync().ConfigureAwait(false);
                    var row = await db.TableRows.Where(r => r.PeriodKeyValue == Jan && r.RowKeyValue == s.RowKey && !r.IsDeleted && db.TableInstances.Any(
                            i => i.Id == r.TableInstanceId && i.PeriodKeyValue == Jan && i.DocumentId == s.Doc.DocumentId))
                        .Select(r => r.Id).SingleAsync().ConfigureAwait(false);
                    db.CellValues.Add(new CellValue(
                        new CellAddress(new PeriodKey(Jan), row, column), s.Doc.TableDefId, new CellValueData { ValueNumeric = 77m, IsCalculated = true }));
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }
            });

    /// <summary>The registry that the formula of the column reads changes, and the job of the marks runs.</summary>
    private static async Task ChangeRegistryOfAsync(Scenario s, string code)
    {
        await using var db = s.Builder.CreateContext();
        var registry = await db.RegistryDefs.SingleAsync(r => db.RegistryUses.Any(
            u => u.RegistryDefId == r.Id && u.SourceKind == RegistryUse.TemplateFormulaSource
                 && db.FormulaDefs.Any(f => f.Id == u.SourceId && db.ColumnDefs.Any(
                     c => c.Id == f.ColumnDefId && c.TableDefId == s.Doc.TableDefId && c.Code == code)))).ConfigureAwait(false);
        registry.BumpDataRevision();
        await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        await new RegistryMonthMarkIntentHandler(db).DispatchAsync(
                JsonSerializer.Serialize(new RecalcIntents.RegistryMonthMarkPayload(registry.Id), JsonSerializerOptions.Web), CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static async Task<List<int>> StaleMonthsAsync(HttpClient client, Scenario s)
    {
        using var status = JsonDocument.Parse(
            await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}/calc-status?periodKey={Jan}").ConfigureAwait(false));
        return [.. status.RootElement.GetProperty("staleMonths").EnumerateArray().Select(m => m.GetProperty("periodKey").GetInt32())];
    }
}
