// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumber.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-shared-number-of-approved-months: a formula of a column without a month stands once for the year, and every month shows it. An approved
/// month never changes by itself (owner): only a total over the months may be another number there. A number that stays says so. A number made of
/// shared values alone stays while a month that shows it is approved, whatever has changed: a collected value, a registry, a month returned to work.
/// </summary>
/// <remarks>The number is made and approved at the real time, like in the product: what is newer than the approval depends on it.</remarks>
public sealed partial class MonthMirrorRowsApiTests
{
    private const string SharedNumber = "SHR";

    /// <summary>The collection brings another value for the input of the formula.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData(new[] { 1, 2, 3 }, false, 10)]
    [InlineData(new[] { 2 }, false, 10)]
    [InlineData(new[] { 1, 2, 3 }, true, 12)]
    [InlineData(new int[0], false, 14)]
    public Task A_collected_value_does_not_change_a_shared_number_of_an_approved_month(int[] approved, bool total, int expected)
        => OnSharedNumberAsync(
            approved, total, expected, registry: false,
            async (s, app, _, page) =>
            {
                await using var scope = app.Services.CreateAsyncScope();
                using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(false);
                await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationRowsAsync(
                    s.Doc.DocumentId, page.TableInstanceId, new PeriodKey(Jan),
                    [new IntegrationRowUpsert(s.RowKey, [new IntegrationRowCell(s.ColumnIds[total ? "M10" : "PLAIN"], IntegrationValue.Number(7m))])],
                    CancellationToken.None).ConfigureAwait(false);
            });

    /// <summary>The formula reads a registry, and somebody adds an entry there: 5 * 2 becomes 5 * 3 with the next calculation.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData(new[] { 1, 2, 3 }, 10)]
    [InlineData(new[] { 2 }, 10)]
    [InlineData(new int[0], 15)]
    public Task A_changed_registry_does_not_change_a_shared_number_of_an_approved_month(int[] approved, int expected)
        => OnSharedNumberAsync(approved, total: false, expected, registry: true, (s, app, client, _) => AddEntryAsync(s, app, client));

    /// <summary>
    /// The whole year is approved, so nothing is written. Then October goes back to work: the other eleven months are still approved and show
    /// the same number. A total follows the edit of October.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData(false, 10)]
    [InlineData(true, 12)]
    public Task A_month_returned_to_work_does_not_change_the_shared_number_of_the_others(bool total, int expected)
        => OnSharedNumberAsync(
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], total, expected, registry: !total,
            async (s, app, client, page) =>
            {
                if (!total)
                {
                    await AddEntryAsync(s, app, client).ConfigureAwait(false);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                }

                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(false));
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 10)).ConfigureAwait(false);
                if (total)
                {
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                    var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false);
                    await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M10", "7"))).ConfigureAwait(false);
                }
            });

    /// <summary>
    /// The sum of the months times a factor follows October as long as the factor is the one of the approval. With another factor the whole number
    /// stays, with a mark: a part of it can't be written.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    [InlineData("nothing", new[] { 1, 2, 3 }, 12)]
    [InlineData("a registry", new[] { 1, 2, 3 }, 10)]
    [InlineData("a registry", new[] { 2 }, 10)]
    [InlineData("a registry", new int[0], 24)]
    [InlineData("a typed factor", new[] { 1, 2, 3 }, 10)]
    [InlineData("a typed factor", new int[0], 24)]
    public Task A_total_times_a_factor_follows_the_months_only_while_the_factor_is_the_approved_one(string changed, int[] approved, int expected)
        => OnSharedNumberAsync(
            approved, total: true, expected, registry: changed == "a registry",
            async (s, app, client, page) =>
            {
                if (changed == "a registry")
                {
                    await AddEntryAsync(s, app, client).ConfigureAwait(false);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                }
                else if (changed == "a typed factor")
                {
                    var before = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false);
                    await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, before, ("PLAIN", "2"))).ConfigureAwait(false);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                }

                var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false);
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M10", "7"))).ConfigureAwait(false);
            },
            factor: true);

    /// <summary>A kept number is a warning: nobody can renew it without returning the approved months, so an open month may be submitted with it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    public Task An_open_month_is_submitted_with_a_kept_shared_number()
        => OnSharedNumberAsync(
            [1, 2, 3], total: false, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await ExpectAsync(
                    app, HttpStatusCode.NoContent,
                    WorkflowStepAsync(client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = Oct, acknowledgeWarnings = true }))
                    .ConfigureAwait(false);
            });

    /// <summary>
    /// 5 is typed, the formula makes 10 of it, the months are approved; then <paramref name="change"/>, and a person has everything calculated.
    /// </summary>
    /// <param name="approved">Approved months.</param>
    /// <param name="total">The formula sums January and October; otherwise it doubles a shared value.</param>
    /// <param name="expected">What January shows in the end.</param>
    /// <param name="registry">The factor of the formula is 2 and one more for every entry of a registry.</param>
    /// <param name="change">What changes after the approval.</param>
    /// <param name="factor">The sum of the months is multiplied: by a shared value, or by one more than the entries of the registry.</param>
    /// <param name="marks">Whether the number has the mark in the end; <c>null</c> - when an approved month keeps the 10.</param>
    private Task OnSharedNumberAsync(
        int[] approved, bool total, int expected, bool registry, Func<Scenario, EcrApiFactory, HttpClient, YearlyPage, Task> change,
        bool factor = false, bool? marks = null)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false);
                (string, string)[] typed = total
                    ? factor && !registry ? [("M1", "5"), ("M10", "5"), ("PLAIN", "1")] : [("M1", "5"), ("M10", "5")]
                    : [("PLAIN", "5")];
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, typed)).ConfigureAwait(false);
                await UntilAsync(async () => await SharedAsync(client, page).ConfigureAwait(false) == 10m).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(false));
                foreach (var month in approved)
                {
                    await ApproveNowAsync(s, month).ConfigureAwait(false);
                }

                await change(s, app, client, page).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                var byItself = await SharedAsync(client, page).ConfigureAwait(false);

                using (var calculated = await client.PostAsJsonAsync(
                           new Uri($"/api/v1/documents/{s.Doc.DocumentId}/recalculate", UriKind.Relative),
                           new { periodKey = 202612, full = true }).ConfigureAwait(false))
                {
                    var text = await calculated.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Assert.True(calculated.IsSuccessStatusCode, $"{(int)calculated.StatusCode}: {text} {app.ErrorsText}");
                }

                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                var shown = await SharedAsync(client, page).ConfigureAwait(false);
                var marked = await MarkedAsync(client, s).ConfigureAwait(false);
                var entries = await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false);
                var seen = $"{(total ? "A total" : "A shared number")} was 10, approved months: [{string.Join(", ", approved)}]; after the change "
                           + $"{byItself}, after a calculation {shown}; January is marked: {marked}, its issues: [{string.Join(", ", entries)}]. ";
                output.WriteLine("SHARED-FACT " + seen);
                Assert.True(shown == expected, $"{seen}Expected {expected}. {await StateAsync(s).ConfigureAwait(false)}");

                // A number that stays says so in the Issues panel, any other one says nothing; the approved month is never "calculated again".
                Assert.False(marked, seen);
                Assert.True((marks ?? (approved.Length > 0 && expected == 10)) == (entries.Count > 0), seen);
                Assert.All(entries, e => Assert.Equal(FormulaError.YearApprovedCode, e.Code));
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, SharedNumber, readsRegistry: registry, monthFormula: false, source: total ? "M10" : "PLAIN").ConfigureAwait(false);
                await using var db = s.Builder.CreateContext();
                var formula = $"[{s.ColumnCodes["PLAIN"]}]";
                if (total)
                {
                    formula = $"[{s.ColumnCodes["M1"]}] + [{s.ColumnCodes["M10"]}]";
                    FormulaRead[] reads = [new FormulaRead("M1"), new FormulaRead("M10")];
                    if (factor && !registry)
                    {
                        formula = $"({formula}) * [{s.ColumnCodes["PLAIN"]}]";
                        reads = [.. reads, new FormulaRead("PLAIN")];
                    }

                    await SetFormulaAsync(db, s, s.Doc.TemplateVersionId, SharedNumber, formula, reads).ConfigureAwait(false);
                }

                if (registry)
                {
                    var code = await RegistryOfAsync(db, s).ConfigureAwait(false);
                    var expression = $"({formula}) * ({(total ? 1 : 2)} + REGCOUNT('{code.Code}', 1 = 1))";
                    await db.FormulaDefs.Where(f => f.Id == code.FormulaId)
                        .ExecuteUpdateAsync(u => u.SetProperty(f => f.Expression, expression)).ConfigureAwait(false);
                }

                var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
                    .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
                db.RolePermissions.AddRange(
                    new RolePermission(role, "Registry.View"), new RolePermission(role, "Registry.EditData"), new RolePermission(role, "Calculation.Recalculate"));
                await db.SaveChangesAsync().ConfigureAwait(false);
            });

    private static async Task<decimal?> SharedAsync(HttpClient client, YearlyPage page)
        => (await RowOnPageAsync(client, page, page.S.RowKey).ConfigureAwait(false)).GetProperty("cells").TryGetProperty(SharedNumber, out var cell)
           && cell.GetString() is { Length: > 0 } text
            ? decimal.Parse(text, CultureInfo.InvariantCulture)
            : null;

    private static async Task<(int FormulaId, int RegistryId, string Code)> RegistryOfAsync(EcrDbContext db, Scenario s)
    {
        var found = await (
            from formula in db.FormulaDefs
            join column in db.ColumnDefs on formula.ColumnDefId equals column.Id
            join use in db.RegistryUses on formula.Id equals use.SourceId
            join definition in db.RegistryDefs on use.RegistryDefId equals definition.Id
            where column.TableDefId == s.Doc.TableDefId && column.Code == SharedNumber && use.SourceKind == Domain.Entities.Configuration.RegistryUse.TemplateFormulaSource
            select new { formula.Id, Registry = definition.Id, definition.Code }).SingleAsync().ConfigureAwait(false);
        return (found.Id, found.Registry, found.Code);
    }

    private static async Task AddEntryAsync(Scenario s, EcrApiFactory app, HttpClient client)
    {
        await using var db = s.Builder.CreateContext();
        var (_, id, code) = await RegistryOfAsync(db, s).ConfigureAwait(false);
        await ExpectAsync(app, HttpStatusCode.Created, client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{code}/entries", UriKind.Relative),
            new
            {
                id = (long?)null,
                registryDefId = id,
                code = "E1",
                display = new { values = new { en = "E1" } },
                parentEntryId = (long?)null,
                values = new Dictionary<string, object?>(),
            })).ConfigureAwait(false);
    }

    private static async Task ApproveNowAsync(Scenario s, int month, DateTime? submittedAt = null)
    {
        await using var db = s.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, 202600 + month);
        state.Submit(userId: 1, submittedAt ?? DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        var content = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(false);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
    }
}
