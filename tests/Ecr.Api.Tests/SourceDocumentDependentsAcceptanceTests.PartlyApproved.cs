using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A source document changes under a month that is approved wholly or in part (<see cref="PartlyApprovedSourceChangeTests"/>).</summary>
public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    /// <summary>The sheet that reads the source is approved, the other sheet of the document is approved or only submitted; then the source changes.</summary>
    /// <param name="otherSheetApproved">The other sheet is approved too: the whole month is.</param>
    /// <returns>
    /// Kinds of the source problems in the panel before and after the change, the name of the approved sheet that reads the source, and the
    /// sheets the row about the changed source names (none when there is no such row).
    /// </returns>
    internal async Task<(List<string?> Before, List<string?> After, string? Sheet, List<string?> Named)> SourceChangesAfterApprovalAsync(
        bool otherSheetApproved)
    {
        var s = await ArrangeAsync(zeroWithoutData: true).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        if (!await db.DocumentSheets.AnyAsync(x => x.DocumentId == s.Consumer.DocumentId && x.SheetDefId == s.Consumer.SheetDefId).ConfigureAwait(true))
        {
            db.DocumentSheets.Add(new DocumentSheet(s.Consumer.DocumentId, s.Consumer.SheetDefId));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var approverName = await NewUserAsync(db, s.Source.ProjectId).ConfigureAwait(true);
        await db.ResourceGrants.Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == s.Source.ProjectId)
            .ExecuteUpdateAsync(g => g.SetProperty(x => x.Level, GrantLevel.Manage)).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var approver = await SignInAsync(app, approverName).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0.81m).ConfigureAwait(true);
        await ExpectConsumerAsync(app, s, 0.81m).ConfigureAwait(true);
        await SettledAsync(db, s).ConfigureAwait(true);

        await SubmitSheetAsync(app, author, s, s.Consumer.SheetDefId).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(approver, s.Consumer)).ConfigureAwait(true);
        await SubmitSheetAsync(app, author, s, s.Reader!.SheetDefId).ConfigureAwait(true);
        if (otherSheetApproved)
        {
            await ExpectAsync(app, HttpStatusCode.NoContent, ApproveAsync(approver, s.Consumer, s.Reader.SheetDefId)).ConfigureAwait(true);
        }

        await SettledAsync(db, s).ConfigureAwait(true);
        var before = await PanelAsync(app, author, s).ConfigureAwait(true);

        await PatchAsync(app, author, s, 0.95m).ConfigureAwait(true);
        await SettledAsync(db, s).ConfigureAwait(true);

        // Set-up: the sheet is still approved and keeps the number of the approval.
        var approved = await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Consumer.DocumentId && a.SheetDefId == s.Consumer.SheetDefId)
            .Select(a => a.Status).SingleAsync().ConfigureAwait(true);
        var kept = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == s.Consumer.RowIds[0] && c.ColumnDefId == s.ConsumerColumnId)
            .Select(c => c.ValueNumeric).SingleAsync().ConfigureAwait(true);
        Assert.Equal((DocumentStatus.Approved, (decimal?)0.81m), (approved, kept));

        // The panel has a short memory: it is asked for ten seconds.
        var until = DateTime.UtcNow.AddSeconds(10);
        var kinds = await PanelAsync(app, author, s).ConfigureAwait(true);
        while (!kinds.Contains(ISourceIssueReader.SourceChangedAfterApproval) && DateTime.UtcNow < until)
        {
            await Task.Delay(500).ConfigureAwait(true);
            kinds = await PanelAsync(app, author, s).ConfigureAwait(true);
        }

        var sheet = await db.SheetDefs.AsNoTracking().Where(x => x.Id == s.Consumer.SheetDefId).Select(x => x.NameL10n).SingleAsync().ConfigureAwait(true);
        List<string?> named = kinds.Contains(ISourceIssueReader.SourceChangedAfterApproval)
            ? await StaleSheetsAsync(app, author, s).ConfigureAwait(true)
            : [];
        return (before, kinds, sheet.Values["en"], named);
    }

    /// <summary>English names of the approved sheets the first row about a changed source names.</summary>
    private static async Task<List<string?>> StaleSheetsAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        using var panel = JsonDocument.Parse(await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Consumer.DocumentId}/calculation-issues?periodKey={PeriodKeyValue}", UriKind.Relative)))
            .ConfigureAwait(false));
        var row = panel.RootElement.GetProperty("sourceIssues").EnumerateArray()
            .First(i => i.GetProperty("kind").GetString() == ISourceIssueReader.SourceChangedAfterApproval);
        return row.TryGetProperty("approvedSheets", out var sheets) && sheets.ValueKind == JsonValueKind.Array
            ? [.. sheets.EnumerateArray().Select(x => x.GetProperty("values").GetProperty("en").GetString())]
            : [];
    }

    private static async Task SubmitSheetAsync(EcrApiFactory app, HttpClient client, Scenario s, int sheetDefId)
        => await ExpectAsync(
                app, HttpStatusCode.NoContent,
                WorkflowAsync(client, s.Consumer, "submit", new { sheetDefId, periodKey = PeriodKeyValue, acknowledgeWarnings = true }))
            .ConfigureAwait(false);
}
