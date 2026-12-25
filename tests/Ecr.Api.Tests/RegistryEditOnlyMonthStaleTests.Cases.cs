// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.Cases.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-registry-change-month-without-run: the edges of the repair - empty rows, one filled row, the recalculation that clears the mark,
/// an approved month, the indirect case and an edit that recalculates one row (card fx-registry-indirect-month-without-run).
/// </summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    private static readonly string[] Recalculate = ["Calculation.Recalculate"];

    /// <summary>Prepared rows with no stored calculated value calculated nothing: a registry change leaves the month alone.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task Prepared_empty_rows_get_no_mark_after_a_registry_change()
    {
        var s = await ArrangeAsync(rowCount: 4).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);
        var calculated = await CalculatedCellsAsync(s).ConfigureAwait(true);
        Assert.True(calculated == 0, $"precondition: nobody typed anything, no calculated value of FX is stored; found {calculated}");

        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);

        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var status = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            !freshness.Stale && !Listed(status, s.PeriodKey) && status.GetProperty("resultsStale").ValueKind != JsonValueKind.True,
            $"expected: no mark for month {s.PeriodKey}, its rows hold no calculated value; " + Describe(status, freshness));
    }

    /// <summary>One typed row among empty ones holds a value calculated from the old registry: the month is marked, by that row.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task One_filled_row_among_empty_ones_marks_the_month()
    {
        var s = await ArrangeAsync(rowCount: 6).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 3, s.InputCode, 5m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 3, s.FormulaCode, 10m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);

        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);

        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var status = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            Stale(status, s.PeriodKey) && freshness.Stale
            && freshness.Registries.Contains(s.RegistryCode, StringComparison.Ordinal),
            $"expected: month {s.PeriodKey} marked by its one filled row, registry {s.RegistryCode} named; " + Describe(status, freshness));
    }

    /// <summary>The mark says "recalculate": a manual recalculation creates a run of the month, and the mark is gone.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task Manual_recalculation_removes_the_mark()
    {
        var s = await ArrangeAsync(extra: Recalculate).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);
        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);
        var marked = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(Stale(marked, s.PeriodKey), $"precondition: the month is marked after the change; {Show(marked, "staleMonths")}");

        await RecalculateAsync(app, client, s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);

        await using (var db = s.Builder.CreateContext())
        {
            var runs = await db.CalculationRuns.AsNoTracking()
                .CountAsync(r => r.ProjectId == s.Document.ProjectId && r.PeriodKey == s.PeriodKey && r.Status == CalculationRun.CurrentStatus)
                .ConfigureAwait(true);
            Assert.True(runs > 0, $"the recalculation left a current run of month {s.PeriodKey}; found {runs}");
        }

        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var status = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            !freshness.Stale && !Listed(status, s.PeriodKey) && status.GetProperty("resultsStale").ValueKind == JsonValueKind.False,
            $"expected: after the recalculation month {s.PeriodKey} is not out of date (resultsStale false); " + Describe(status, freshness));
    }

    /// <summary>An approved month is marked too, but as information: it is locked by its approval and is not recalculated.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task Approved_month_shows_the_mark_with_the_approved_reason()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);

        await using (var db = s.Builder.CreateContext())
        {
            var userId = await db.Users.Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            var state = new ApprovalState(s.Document.DocumentId, s.Document.SheetDefId, s.PeriodKey);
            state.Submit(userId, DateTime.UtcNow);
            state.Approve(userId, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            _ = await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);

        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var status = await StatusAsync(app, client, s).ConfigureAwait(true);
        var month = status.GetProperty("staleMonths").EnumerateArray()
            .Where(m => m.GetProperty("periodKey").GetInt32() == s.PeriodKey)
            .Select(m => (Recalculable: m.GetProperty("recalculable").GetBoolean(), Reason: m.GetProperty("lockedReason").GetString()))
            .ToList();
        Assert.True(
            freshness.Stale && month.Count == 1 && !month[0].Recalculable
            && string.Equals(month[0].Reason, CalcLockedReasons.Approved, StringComparison.Ordinal)
            && status.GetProperty("resultsStale").ValueKind == JsonValueKind.False,
            $"expected: month {s.PeriodKey} listed with lockedReason '{CalcLockedReasons.Approved}', recalculable false, resultsStale false; "
            + Describe(status, freshness));
    }

    /// <summary>
    /// Indirect case (card fx-registry-indirect-month-without-run): a formula that reads a formula cell, and the edit of an input that no
    /// formula reads.
    /// </summary>
    /// <remarks>
    /// FY = [FX] * 3 reads the cell FX, and only FX reads the registry (its edge; FY has none). C2 = 21 is typed: FX = 42, FY = 126, both
    /// from the registry as it was. The registry changes; then the person types C1, which no formula reads: neither FX nor FY is
    /// calculated again, both still hold numbers of the old registry, and the month must stay marked. The rule does not look at the stamp of
    /// a row any more: a stored calculated value of the column of FX, and no run, is enough.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-indirect-month-without-run")]
    public async Task A_formula_that_reads_a_registry_cell_keeps_the_mark_after_an_edit_of_another_input()
    {
        var s = await ArrangeAsync(indirect: true).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.IndirectCode!, 126m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);

        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.OtherInputCode, 7m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);

        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var status = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            Stale(status, s.PeriodKey) && freshness.Stale && freshness.Registries.Contains(s.RegistryCode, StringComparison.Ordinal),
            $"expected: FX = 42 and FY = 126 come from registry {s.RegistryCode} as it was before the change; the later edit of "
            + $"{s.OtherInputCode} calculated neither; month {s.PeriodKey} is marked; " + Describe(status, freshness));
    }

    /// <summary>
    /// One row is recalculated by an edit after the change, the other is not: the month stays marked. An edit writes one entry of the
    /// calculation for the row it touches, and the other row still holds the old number; the mark must not read that entry as "fresh".
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task One_row_recalculated_by_an_edit_after_the_change_does_not_clear_the_mark()
    {
        var s = await ArrangeAsync(rowCount: 2).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await PatchAsync(app, client, s, 1, s.InputCode, 5m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 1, s.FormulaCode, 10m).ConfigureAwait(true);

        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 22m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 44m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);

        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var status = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            Stale(status, s.PeriodKey) && freshness.Stale && freshness.Registries.Contains(s.RegistryCode, StringComparison.Ordinal),
            $"expected: row 0 was recalculated by its edit, row 1 still holds 10 of the old registry {s.RegistryCode}; "
            + $"month {s.PeriodKey} is marked; " + Describe(status, freshness));
    }

    private static bool Listed(JsonElement status, int periodKey)
        => status.GetProperty("staleMonths").EnumerateArray().Any(m => m.GetProperty("periodKey").GetInt32() == periodKey);

    /// <summary>The manual recalculation of the month, or of one sheet (<c>POST …/recalculate</c>), waited for until its job succeeds.</summary>
    private static async Task RecalculateAsync(EcrApiFactory app, HttpClient client, Scenario s, int? sheetDefId = null)
    {
        var accepted = await ExpectAsync(
                app, HttpStatusCode.Accepted,
                client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/recalculate", UriKind.Relative),
                    new { periodKey = s.PeriodKey.ToString(CultureInfo.InvariantCulture), sheetDefId }))
            .ConfigureAwait(false);
        var jobId = JsonDocument.Parse(accepted).RootElement.GetProperty("jobId").GetString()!;

        var deadline = DateTime.UtcNow + RecalcDeadline;
        while (true)
        {
            var body = await ExpectAsync(
                    app, HttpStatusCode.OK,
                    client.GetAsync(new Uri($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}", UriKind.Relative)))
                .ConfigureAwait(false);
            var state = JsonDocument.Parse(body).RootElement.GetProperty("state").GetString();
            if (state is not ("Queued" or "Running"))
            {
                Assert.True(state == "Succeeded", $"job {jobId}: {body}\n{app.ErrorsText}");
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, $"job {jobId} did not finish: {body}\n{app.ErrorsText}");
            await Task.Delay(150).ConfigureAwait(false);
        }
    }
}
