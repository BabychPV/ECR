// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.ApproveOutdated.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A sheet whose number got out of date after its submission is approved only by a person who was told so and confirms it.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The dialog and the refusal without a confirmation carry the same facts; a confirmation of older facts is refused; the confirmed
    /// approval goes through, stays in the history with what was known, and changes no number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task An_outdated_sheet_is_approved_only_with_a_confirmation_of_what_changed()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var submitted = await WorkflowAsync(
            approver, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
        Assert.True((await OutOfDateAsync(approver, s).ConfigureAwait(true)).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined);

        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 6m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        var shown = await OutOfDateAsync(approver, s).ConfigureAwait(true);
        var change = Assert.Single(shown.GetProperty("changes").EnumerateArray());
        Assert.Equal(b.Document.SheetDefId, change.GetProperty("sheetDefId").GetInt32());
        Assert.Equal(s.PeriodKey, change.GetProperty("periodKey").GetInt32());
        Assert.False(string.IsNullOrEmpty(change.GetProperty("changedBy").GetString()));
        var older = shown.GetProperty("hash").GetString();

        // A script or an old client: no confirmation, the same facts in the refusal.
        var refused = await ApproveAsync(approver, s, null).ConfigureAwait(true);
        Assert.True(refused.Status == HttpStatusCode.Conflict, $"{(int)refused.Status} {refused.Body}");
        Assert.Contains("err.ECR-DOC-0409.approvalOutOfDate\"", refused.Body, StringComparison.Ordinal);
        Assert.Contains(older!, refused.Body, StringComparison.Ordinal);

        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 7m).ConfigureAwait(true);
        var changed = await ApproveAsync(approver, s, older).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, changed.Status);
        Assert.Contains("err.ECR-DOC-0409.approvalOutOfDateChanged", changed.Body, StringComparison.Ordinal);

        var now = (await OutOfDateAsync(approver, s).ConfigureAwait(true)).GetProperty("hash").GetString();
        var approved = await ApproveAsync(approver, s, now).ConfigureAwait(true);
        Assert.True(approved.Status == HttpStatusCode.NoContent, approved.Body);

        Assert.Equal(40m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        await using var db = s.Builder.CreateContext();
        var kept = await db.ApprovalEvents.AsNoTracking()
            .SingleAsync(e => e.DocumentId == s.Document.DocumentId && e.Action == ApprovalAction.Approve).ConfigureAwait(true);
        Assert.StartsWith("outOfDate=", kept.Reason, StringComparison.Ordinal);
        var record = JsonDocument.Parse(kept.Reason!["outOfDate=".Length..]).RootElement;
        Assert.Equal(1, record.GetProperty("n").GetInt32());
        Assert.Equal(b.Document.SheetDefId, record.GetProperty("s")[0].GetProperty("i").GetInt32());
    }

    /// <summary>A sheet with up-to-date numbers asks nothing: a script that approves as before still does.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task An_up_to_date_sheet_is_approved_without_a_question()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, _) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var submitted = await WorkflowAsync(
            approver, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);

        var approved = await ApproveAsync(approver, s, null).ConfigureAwait(true);
        Assert.True(approved.Status == HttpStatusCode.NoContent, approved.Body);
        await using var db = s.Builder.CreateContext();
        Assert.Null((await db.ApprovalEvents.AsNoTracking()
            .SingleAsync(e => e.DocumentId == s.Document.DocumentId && e.Action == ApprovalAction.Approve).ConfigureAwait(true)).Reason);
    }

    private static Task<(HttpStatusCode Status, string Body)> ApproveAsync(HttpClient client, Stand s, string? confirmed)
        => WorkflowAsync(
            client, s, "approve",
            new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, approved = true, confirmedOutOfDate = confirmed });

    private static async Task<JsonElement> OutOfDateAsync(HttpClient client, Stand s)
    {
        var page = await JsonAsync(
            await client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/sheets/{s.Document.SheetDefId}/changes-since-submission?periodKey={s.PeriodKey}",
                UriKind.Relative)).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        return page.TryGetProperty("outOfDate", out var facts) ? facts : default;
    }
}
