using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Which approvals write down when their numbers were calculated, and what the month is marked by afterwards.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The original is calculated and approved, then its input changes, then a copy of the sheet is approved. The original is returned, calculated and
    /// approved again: it holds the new input, the copy was approved after the change, so nothing in the month is out of date.
    /// </summary>
    /// <remarks>
    /// Methodologies calculate the original only. Its moment is from before the change, and said of the copy it kept the month marked until somebody
    /// returned the copy too.
    /// </remarks>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-copy-own-moment")]
    public async Task An_approved_copy_does_not_keep_the_mark_of_the_original_that_was_calculated_again()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen"], s, GrantLevel.Manage).ConfigureAwait(true);
        using var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);
        var copyId = await AddSubmittedCopyAsync(s).ConfigureAwait(true);
        await SubmitFirstSheetAsync(approver, s).ConfigureAwait(true);
        await ApproveUpToDateAsync(approver, s).ConfigureAwait(true);

        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 6m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(40m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        await ApproveUpToDateAsync(approver, s, copyId).ConfigureAwait(true);
        var before = await StaleNowAsync(admin, s).ConfigureAwait(true);
        Assert.True(before is [var only] && only == $"{s.PeriodKey}:approved:False", $"precondition: the original is marked: {string.Join(", ", before)}");

        var returned = await WorkflowAsync(
            approver, s, "reopen", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction" }).ConfigureAwait(true);
        Assert.True((int)returned.Status < 300, $"{(int)returned.Status} {returned.Body}");
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(60m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        await SubmitFirstSheetAsync(approver, s).ConfigureAwait(true);
        await ApproveUpToDateAsync(approver, s).ConfigureAwait(true);

        var after = await StaleNowAsync(admin, s).ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        Assert.Equal(
            [DocumentStatus.Approved, DocumentStatus.Approved],
            await db.ApprovalStates.AsNoTracking()
                .Where(a => a.DocumentId == s.Document.DocumentId && a.SheetDefId == s.Document.SheetDefId && a.PeriodKey == s.PeriodKey)
                .Select(a => a.Status).ToListAsync().ConfigureAwait(true));
        Assert.True(
            after.Count == 0,
            $"The original was calculated after the change and the copy approved after it, and the month is still marked: {string.Join(", ", after)}. {app.ErrorsText}");
        Assert.Empty(await SinceRecordsAsync(s, copyId).ConfigureAwait(true));
    }

    /// <summary>Two people sign one after the other: the first signature approves nothing and writes nothing, the last one writes one record.</summary>
    /// <remarks>Mutation: write the record on every step - two records.</remarks>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-while-the-input-is-saved")]
    public async Task An_approval_in_several_steps_writes_the_moment_of_its_numbers_once()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, _) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        var others = await ApproverRolesAsync(s).ConfigureAwait(true);
        using var first = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var firstRole = Assert.Single((await ApproverRolesAsync(s).ConfigureAwait(true)).Except(others));
        using var second = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var secondRole = Assert.Single((await ApproverRolesAsync(s).ConfigureAwait(true)).Except(others).Except([firstRole]));
        await using (var db = s.Builder.CreateContext())
        {
            var route = new ApprovalRoute(EcrCode.Create($"TWO{Guid.NewGuid():N}"[..20].ToUpperInvariant()), Name("Two steps"), s.Document.ProjectId);
            route.AddStep(firstRole);
            route.AddStep(secondRole);
            db.ApprovalRoutes.Add(route);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await SubmitFirstSheetAsync(first, s).ConfigureAwait(true);
        await ApproveUpToDateAsync(first, s).ConfigureAwait(true);
        Assert.Empty(await SinceRecordsAsync(s, copyId: null).ConfigureAwait(true));

        await ApproveUpToDateAsync(second, s).ConfigureAwait(true);

        var since = Assert.Single(await SinceRecordsAsync(s, copyId: null).ConfigureAwait(true));
        await using var check = s.Builder.CreateContext();
        var started = await check.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == s.Document.DocumentId && r.PeriodKey == s.PeriodKey && r.Status == "Current")
            .Select(r => r.StartedAt).SingleAsync().ConfigureAwait(true);
        Assert.True((since - started).Duration() <= TimeSpan.FromMilliseconds(1), $"written {since:O}, the calculation started {started:O}");
    }

    /// <summary>An approval confirmed with old numbers keeps what was known in its history and has no second moment beside it.</summary>
    /// <remarks>Mutation: <c>EnsureConfirmedAsync</c> returns the moment also with the confirmed reason - one record.</remarks>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-while-the-input-is-saved")]
    public async Task An_approval_confirmed_with_old_numbers_writes_no_second_moment()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        await SubmitFirstSheetAsync(approver, s).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 6m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        var hash = (await OutOfDateAsync(approver, s).ConfigureAwait(true)).GetProperty("hash").GetString();

        var approved = await ApproveAsync(approver, s, hash).ConfigureAwait(true);

        Assert.True(approved.Status == HttpStatusCode.NoContent, $"{(int)approved.Status} {approved.Body}");
        Assert.Empty(await SinceRecordsAsync(s, copyId: null).ConfigureAwait(true));
        await using var db = s.Builder.CreateContext();
        var reason = await db.ApprovalEvents.AsNoTracking()
            .Where(e => e.DocumentId == s.Document.DocumentId && e.Action == ApprovalAction.Approve).Select(e => e.Reason)
            .SingleAsync().ConfigureAwait(true);
        Assert.StartsWith("outOfDate=", reason, StringComparison.Ordinal);
    }

    private static async Task SubmitFirstSheetAsync(HttpClient client, Stand s)
    {
        var submitted = await WorkflowAsync(
            client, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(false);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"submit: {(int)submitted.Status} {submitted.Body}");
    }

    /// <summary>Approves without confirming anything; refused if the person has to be told that the numbers are old.</summary>
    private static async Task ApproveUpToDateAsync(HttpClient client, Stand s, long? sheetCopyId = null)
    {
        var approved = await WorkflowAsync(
            client, s, "approve", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, approved = true, sheetCopyId }).ConfigureAwait(false);
        Assert.True(approved.Status == HttpStatusCode.NoContent, $"approve: {(int)approved.Status} {approved.Body}");
    }

    private static async Task<List<string>> StaleNowAsync(HttpClient client, Stand s)
    {
        // The answer of the calculation status is kept for a few seconds.
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        return await StaleMonthsAsync(client, s).ConfigureAwait(false);
    }

    /// <summary>A copy of the first sheet, with its own row in the month and waiting for its approval.</summary>
    private async Task<long> AddSubmittedCopyAsync(Stand s)
    {
        await using var db = s.Builder.CreateContext();
        (await db.SheetDefs.SingleAsync(d => d.Id == s.Document.SheetDefId).ConfigureAwait(false)).SetCopyable(true);
        var original = await db.DocumentSheets
            .SingleAsync(d => d.DocumentId == s.Document.DocumentId && d.SheetDefId == s.Document.SheetDefId && d.CopyOfId == null).ConfigureAwait(false);
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(s.PeriodKey);
        var now = DateTime.UtcNow;
        db.TableInstances.Add(new TableInstance(key, instanceId, s.Document.DocumentId, s.Document.TableDefId, now, copy.Id));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create(s.RowKeys[0]), 1, now));
        var state = new ApprovalState(s.Document.DocumentId, s.Document.SheetDefId, s.PeriodKey, copy.Id);
        state.Submit(1, now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return copy.Id;
    }

    /// <summary>The roles that may approve in the project.</summary>
    private static async Task<List<int>> ApproverRolesAsync(Stand s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.ResourceGrants.AsNoTracking()
            .Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == s.Document.ProjectId && g.Level == GrantLevel.Approve)
            .Select(g => g.RoleId).Distinct().ToListAsync().ConfigureAwait(false);
    }

    /// <summary>The moments written down for the approvals of the first sheet or of its copy, in plain words as they lie in the journal.</summary>
    private static async Task<List<DateTime>> SinceRecordsAsync(Stand s, long? copyId)
    {
        await using var db = s.Builder.CreateContext();
        var id = await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Document.DocumentId && a.SheetDefId == s.Document.SheetDefId && a.PeriodKey == s.PeriodKey && a.SheetCopyId == copyId)
            .Select(a => a.Id).SingleAsync().ConfigureAwait(false);
        var key = string.Create(CultureInfo.InvariantCulture, $"sheet-approval:{id}");
        var records = await db.Database.SqlQuery<string>(
                $"SELECT NewJson AS Value FROM aud.StructureChange WHERE EntityType = N'SheetRecalc' AND Operation = N'ApprovedNumbers' AND CorrelationId = {key}")
            .ToListAsync().ConfigureAwait(false);
        return
        [
            .. records.Select(json => DateTime.ParseExact(
                JsonDocument.Parse(json).RootElement.GetProperty("since").GetString()!, "yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture)),
        ];
    }
}
