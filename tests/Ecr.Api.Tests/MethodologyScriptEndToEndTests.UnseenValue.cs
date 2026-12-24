// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.UnseenValue.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A value no calculation has seen, with the automatic recalculation after an edit switched off: nothing is queued, so nothing but the
/// submission and the approval themselves can tell the person that the numbers don't hold the value.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>What the value waits in front of.</summary>
    public enum Unseen
    {
        /// <summary>The month was calculated, then the value was entered in the sheet itself.</summary>
        AfterCalculation,

        /// <summary>The month was calculated, then the value was entered in another sheet the methodology reads.</summary>
        AfterCalculationInAnotherSheet,

        /// <summary>The month was never calculated: its numbers are empty.</summary>
        NeverCalculated,
    }

    /// <summary>The submission is refused with the reason and what to do.</summary>
    [Theory]
    [InlineData(Unseen.AfterCalculation)]
    [InlineData(Unseen.AfterCalculationInAnotherSheet)]
    [InlineData(Unseen.NeverCalculated)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_value_no_calculation_has_seen_stops_the_submission(Unseen value)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: value != Unseen.NeverCalculated).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, value == Unseen.AfterCalculationInAnotherSheet ? b : s, rowIndex: 0, 30m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);

        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var (status, body) = await WorkflowAsync(author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true })
            .ConfigureAwait(true);

        Assert.True(status == HttpStatusCode.UnprocessableEntity, $"{value}: submitted with {(int)status} {body}");
        Assert.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, body, StringComparison.Ordinal);
    }

    /// <summary>The sheet was submitted with numbers that held its values; then another sheet the methodology reads was changed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_value_no_calculation_has_seen_stops_the_approval()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var submitted = await WorkflowAsync(author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true })
            .ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);

        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 30m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        var shown = await ResultsAsync(u.Worker, s).ConfigureAwait(true);

        var (status, body) = await WorkflowAsync(
                approver, s, "approve", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, approved = true, reason = (string?)null })
            .ConfigureAwait(true);

        Assert.True(status == HttpStatusCode.UnprocessableEntity, $"approved with {(int)status} {body}; the numbers: {string.Join(", ", shown)}");
    }

    /// <summary>
    /// What clears the mark of a submitted sheet: a recalculation, and it stays submitted. The return alone doesn't; after it the
    /// sheet waits for a recalculation too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task The_mark_of_a_submitted_sheet_is_cleared_by_a_recalculation_not_by_the_return(bool returned)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var sheet = new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true };
        Assert.Equal(HttpStatusCode.NoContent, (await WorkflowAsync(author, s, "submit", sheet).ConfigureAwait(true)).Status);
        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 30m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        if (returned)
        {
            var back = await WorkflowAsync(
                approver, s, "approve", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, approved = false, reason = "Recalculate it" })
                .ConfigureAwait(true);
            Assert.True(back.Status == HttpStatusCode.NoContent, back.Body);
            await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await WorkflowAsync(author, s, "submit", sheet).ConfigureAwait(true)).Status);
        }

        var before = Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true));
        Assert.Equal((40m, true), (before.Value, before.Stale));

        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        var after = Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true));
        Assert.Equal((300m, false), (after.Value, after.Stale));
        await using var db = s.Builder.CreateContext();
        Assert.Equal(
            returned ? DocumentStatus.Rejected : DocumentStatus.Submitted,
            await db.ApprovalStates.Where(x => x.DocumentId == s.Document.DocumentId && x.SheetDefId == s.Document.SheetDefId)
                .Select(x => x.Status).SingleAsync().ConfigureAwait(true));
    }

    private EcrApiFactory AppWithoutAutomaticRecalculation()
        => new(sql) { Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = "false" } };

    /// <summary>Two sheets; the methodology writes to the first and reads both: value times the sum of the second.</summary>
    private async Task<(Stand First, Stand Second, Users Users)> UnseenStandAsync(EcrApiFactory app, bool calculate)
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(false);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(false);
        await using (var db = s.Builder.CreateContext())
        {
            var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(false);
            document.IncludeSheet(s.Document.SheetDefId);
            document.IncludeSheet(b.Document.SheetDefId);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var u = await SignInAllAsync(app, s).ConfigureAwait(false);
        var m = await CreateScriptVersionAsync(u.Author, "U").ConfigureAwait(false);
        await SaveTextAsync(
            u.Author, m,
            $"rows from {s.TableCode};\ntable Src = {b.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * Sum(Src.{b.ValueColumn});").ConfigureAwait(false);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":40}""").ConfigureAwait(false);
        await PublishAsync(u.Publisher, m).ConfigureAwait(false);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(false);
        if (calculate)
        {
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(false);
            Assert.Equal(40m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(false)).Value);
        }
        else
        {
            Assert.Equal(0, await RunsAsync(s, s.PeriodKey).ConfigureAwait(false));
        }

        return (s, b, u);
    }

    /// <summary>The edit left no calculation behind: the switch is really off.</summary>
    private static async Task NothingQueuedAsync(EcrApiFactory app, Users u, Stand s)
    {
        var runs = await RunsAsync(s, s.PeriodKey).ConfigureAwait(false);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(false);
        Assert.Equal(runs, await RunsAsync(s, s.PeriodKey).ConfigureAwait(false));
    }

    private static async Task<(HttpStatusCode Status, string Body)> WorkflowAsync(HttpClient client, Stand s, string action, object body)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/{action}", UriKind.Relative), body).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }
}
