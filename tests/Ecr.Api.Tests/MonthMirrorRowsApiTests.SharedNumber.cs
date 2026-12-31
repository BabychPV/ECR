// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumber.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

public abstract partial class MonthMirrorTestsBase
{
    private protected const string SharedNumber = "SHR";
}

/// <summary>
/// fx-shared-number-of-approved-months: a formula of a column without a month stands once for the year, and every month shows it. An approved
/// month never changes by itself (owner): only a total over the months may be another number there. A number that stays says so. A number made of
/// shared values alone stays while a month that shows it is approved, whatever has changed: a collected value, a registry, a month returned to work.
/// </summary>
/// <remarks>The number is made and approved at the real time, like in the product: what is newer than the approval depends on it.</remarks>
[Collection("SqlServer")]
public sealed partial class MonthMirrorSharedNumberTests(SqlServerFixture sql, ITestOutputHelper output) : MonthMirrorTestsBase(sql, output)
{
    /// <summary>
    /// The collection brings another value for the input of the formula. A shared one waits while a month is approved, so the number has nothing to
    /// say; a value of October comes in, and the total follows it.
    /// </summary>
    /// <remarks>The collection never writes over a value a person typed, so its cell has a collected value, or none, before.</remarks>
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
            async (_, app, _, page) =>
            {
                var collecting = CollectAsync(app, page, total ? "M10" : "PLAIN", 7m);
                if (total || !approved.Contains(1))
                {
                    await collecting.ConfigureAwait(false);
                    return;
                }

                // The shared value belongs to January, and that is approved: the jobs that collect catch this refusal and say so.
                var refused = await Assert.ThrowsAsync<AccessDeniedException>(() => collecting).ConfigureAwait(false);
                Assert.Equal("DocumentApproved", refused.Details?.GetValueOrDefault("reason")?.ToString());
            },
            marks: false, collected: true);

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
    [InlineData("an unchanged registry", new[] { 1, 2, 3 }, 12)]
    [InlineData("a typed factor", new int[0], 24)]
    public Task A_total_times_a_factor_follows_the_months_only_while_the_factor_is_the_approved_one(string changed, int[] approved, int expected)
        => OnSharedNumberAsync(
            approved, total: true, expected, registry: changed.EndsWith("registry", StringComparison.Ordinal),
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

    /// <summary>
    /// A shared value a formula of an approved month reads can't be typed at all, so the number has no reason to stay: it follows October.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    public Task A_factor_of_an_approved_month_can_not_be_typed_and_the_number_follows_the_months()
        => OnSharedNumberAsync(
            [1, 2, 3], total: true, expected: 12, registry: false,
            async (s, app, client, page) =>
            {
                var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false);
                using (var refused = await page.PatchSeenRowAsync(client, row, ("PLAIN", "2")).ConfigureAwait(false))
                {
                    var text = await refused.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{(int)refused.StatusCode}: {text}");
                    Assert.Contains("DependentMonthsLocked", text, StringComparison.Ordinal);
                }

                await TypeAsync(app, client, page, ("M10", "7")).ConfigureAwait(false);
            },
            factor: true);

    /// <summary>
    /// A choice by the months is no total, as its constants can be the number itself. It follows the open months all the same: nothing else in it
    /// can change without a move to another version, and that is refused.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    public Task A_choice_over_the_months_follows_an_open_month()
        => OnSharedNumberAsync(
            [1, 2, 3], total: true, expected: 12, registry: false,
            (_, app, client, page) => TypeAsync(app, client, page, ("M10", "7")),
            text: (months, _) => $"IF({months} > 0, {months}, 0)");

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
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                Assert.Single(await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false));

                // The marks of a changed registry are the work of a job of the registry, not of the document: until it ends nobody can submit.
                var (status, text, tries) = (default(HttpStatusCode), string.Empty, 0);
                await UntilAsync(async () =>
                {
                    using var answer = await WorkflowStepAsync(
                        client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = Oct, acknowledgeWarnings = true }).ConfigureAwait(false);
                    (status, text, tries) = (answer.StatusCode, await answer.Content.ReadAsStringAsync().ConfigureAwait(false), tries + 1);
                    return !text.Contains("ownRecalculationPending", StringComparison.Ordinal);
                }).ConfigureAwait(false);
                output.WriteLine($"SUBMIT-FACT {(int)status} at try {tries}");
                Assert.True(status == HttpStatusCode.NoContent, $"{(int)status} at try {tries}: {text} {await StateAsync(s).ConfigureAwait(false)}");
            });

    /// <summary>An old error of the number goes when it could be calculated again: it stays because of the approval, not because of the error.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    public Task A_kept_number_loses_an_error_that_is_gone()
        => OnSharedNumberAsync(
            [2], total: true, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                var error = Assert.Single(await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false));
                Assert.NotEqual(FormulaError.YearApprovedCode, error.Code);
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
            },
            marks: false, text: (months, count) => $"({months}) / {count}", stored: 10m);

    /// <summary>The number stays, and today it could not be calculated at all: the panel says so too.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-number-of-approved-months")]
    public Task A_kept_number_that_could_not_be_calculated_today_has_a_mark()
        => OnSharedNumberAsync(
            [1, 2, 3], total: true, expected: 10, registry: true,
            (s, app, client, _) => AddEntryAsync(s, app, client),
            marks: true, text: (months, count) => $"({months}) / (1 - {count})");
}

public abstract partial class MonthMirrorTestsBase
{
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
    /// <param name="collected">What changes later is a collected value and not a typed one.</param>
    /// <param name="text">Another formula, from the text of the months and that of the number of entries of the registry.</param>
    /// <param name="stored">The number January has already, before anything is typed.</param>
    /// <param name="layout">Layout of the template version.</param>
    /// <param name="setting"><c>Collection:MonthColumnRouting</c>: without it only a year template keeps the number once a year.</param>
    /// <param name="changedAfterSubmission">January is submitted, not approved, and its number changes after that: the sheet says so.</param>
    private protected Task OnSharedNumberAsync(
        int[] approved, bool total, int expected, bool registry, Func<Scenario, EcrApiFactory, HttpClient, YearlyPage, Task> change,
        bool factor = false, bool? marks = null, bool collected = false, Func<string, string, string>? text = null, decimal? stored = null,
        bool changedAfterSubmission = false, TemplateLayout layout = TemplateLayout.YearWithMonthColumns, bool setting = false)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false);
                if (collected)
                {
                    if (total)
                    {
                        await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M1", "5"))).ConfigureAwait(false);
                    }

                    await CollectAsync(app, page, total ? "M10" : "PLAIN", 5m).ConfigureAwait(false);
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                }
                else
                {
                    (string, string)[] typed = !total ? [("PLAIN", "5")]
                        : factor && !registry ? [("M1", "5"), ("M10", "5"), ("PLAIN", "1")]
                        : [("M1", "5"), ("M10", "5")];
                    await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, typed)).ConfigureAwait(false);
                }

                await UntilAsync(async () => await SharedAsync(client, page).ConfigureAwait(false) == 10m).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(false));
                if (registry && approved.Length > 0)
                {
                    // Like the night does it: only a calculation tells which state of a registry a number has.
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                }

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
                    var answer = await calculated.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Assert.True(calculated.IsSuccessStatusCode, $"{(int)calculated.StatusCode}: {answer} {app.ErrorsText}");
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
                Assert.True(marked == changedAfterSubmission, seen);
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

                    await SetFormulaAsync(
                        db, s, s.Doc.TemplateVersionId, SharedNumber, registry ? formula : text?.Invoke(formula, string.Empty) ?? formula, reads).ConfigureAwait(false);
                }

                if (registry)
                {
                    var code = await RegistryOfAsync(db, s).ConfigureAwait(false);

                    // The registry is older than the calculations of the test, and younger than the document.
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE doc.Document SET CreatedAt = DATEADD(HOUR, -2, CreatedAt) WHERE Id = {s.Doc.DocumentId};
                        UPDATE cfg.RegistryDef SET DataChangedAt = DATEADD(HOUR, -1, SYSUTCDATETIME()) WHERE Id = {code.RegistryId};
                        """).ConfigureAwait(false);
                    var count = $"REGCOUNT('{code.Code}', 1 = 1)";
                    var expression = text?.Invoke(formula, count) ?? $"({formula}) * ({(total ? 1 : 2)} + {count})";
                    await db.FormulaDefs.Where(f => f.Id == code.FormulaId)
                        .ExecuteUpdateAsync(u => u.SetProperty(f => f.Expression, expression)).ConfigureAwait(false);
                }

                if (stored is { } number)
                {
                    var january = (await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false)).Id;
                    var column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == SharedNumber)
                        .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                        VALUES ({Jan}, {january}, {column}, {s.Doc.TableDefId}, {number}, 1)
                        """).ConfigureAwait(false);
                }

                var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
                    .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
                db.RolePermissions.AddRange(
                    new RolePermission(role, "Registry.View"), new RolePermission(role, "Registry.EditData"), new RolePermission(role, "Calculation.Recalculate"));
                await db.SaveChangesAsync().ConfigureAwait(false);
            },
            layout: layout, setting: setting);

    private protected static async Task CollectAsync(EcrApiFactory app, YearlyPage page, string alias, decimal value)
    {
        var s = page.S;

        // A column of October is collected through the table of October, as the jobs do it: a month outside the period is no cell of that period.
        var (instance, period) = alias == "M10" ? (InstanceOf(s, Oct), Oct) : (page.TableInstanceId, Jan);
        await using var scope = app.Services.CreateAsyncScope();
        using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(false);
        var patcher = scope.ServiceProvider.GetRequiredService<ICellPatcher>();
        var written = await patcher.ApplyIntegrationRowsAsync(
            s.Doc.DocumentId, instance, new PeriodKey(period),
            [new IntegrationRowUpsert(s.RowKey, [new IntegrationRowCell(s.ColumnIds[alias], IntegrationValue.Number(value))])],
            CancellationToken.None).ConfigureAwait(false);
        if (written.Applied > 0)
        {
            // As the collecting job does. Without it the outbox waits a minute for its caller, twice in each case.
            await scope.ServiceProvider.GetRequiredService<ICalculationTrigger>()
                .RequestAsync(s.Doc.DocumentId, new PeriodKey(period), CancellationToken.None).ConfigureAwait(false);
            await patcher.RecalculationQueuedAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private protected static async Task<decimal?> SharedAsync(HttpClient client, YearlyPage page)
        => (await RowOnPageAsync(client, page, page.S.RowKey).ConfigureAwait(false)).GetProperty("cells").TryGetProperty(SharedNumber, out var cell)
           && cell.GetString() is { Length: > 0 } text
            ? decimal.Parse(text, CultureInfo.InvariantCulture)
            : null;

    private protected static async Task<(int FormulaId, int RegistryId, string Code)> RegistryOfAsync(EcrDbContext db, Scenario s)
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

    private protected static async Task AddEntryAsync(Scenario s, EcrApiFactory app, HttpClient client)
    {
        await using var db = s.Builder.CreateContext();
        var (_, id, code) = await RegistryOfAsync(db, s).ConfigureAwait(false);
        await AddEntryAsync(app, client, id, code).ConfigureAwait(false);
    }

    private protected static Task<string> AddEntryAsync(EcrApiFactory app, HttpClient client, int registryId, string code)
        => ExpectAsync(app, HttpStatusCode.Created, client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{code}/entries", UriKind.Relative),
            new
            {
                id = (long?)null,
                registryDefId = registryId,
                code = "E1",
                display = new { values = new { en = "E1" } },
                parentEntryId = (long?)null,
                values = new Dictionary<string, object?>(),
            }));

    private protected static async Task ApproveNowAsync(Scenario s, int month, DateTime? submittedAt = null)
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
