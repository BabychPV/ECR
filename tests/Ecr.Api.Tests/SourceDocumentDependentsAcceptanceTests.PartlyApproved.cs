using System.Net;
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
    internal async Task SourceChangesAfterApprovalAsync(bool otherSheetApproved)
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

        Assert.True(
            kinds.Contains(ISourceIssueReader.SourceChangedAfterApproval),
            $"The approved sheet keeps 0.81, the source holds 0.95, and the panel does not name it: [{string.Join(", ", kinds)}]"
            + $" (before the change: [{string.Join(", ", before)}])");
    }

    private static async Task SubmitSheetAsync(EcrApiFactory app, HttpClient client, Scenario s, int sheetDefId)
        => await ExpectAsync(
                app, HttpStatusCode.NoContent,
                WorkflowAsync(client, s.Consumer, "submit", new { sheetDefId, periodKey = PeriodKeyValue, acknowledgeWarnings = true }))
            .ConfigureAwait(false);
}
