using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number itself: a submitted sheet reads a sheet whose formula the migration changed, and somebody approves it while the
/// recalculation could not be queued. When the queue works again, the approved number is the one of a full recalculation.
/// </summary>
/// <remarks>
/// Red before the fix: the approval passed, the recalculation skipped the approved sheet, and it kept 42 for good while the sheet it
/// reads shows 44.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Approved_number_is_the_one_of_the_full_recalculation_when_the_queue_failed_after_a_migration()
    {
        var s = await ArrangeAsync(Target.OnlyLabels, extraPermission: "Document.View").ConfigureAwait(true);
        await ProjectWindowAsync(s, open: true).ConfigureAwait(true);
        var changed = await AddFormulaSheetAsync(s, "FRM", targetExpression: "2 * 22").ConfigureAwait(true);
        var reader = await AddFormulaSheetAsync(s, "RDR", expression: "[FRM].[T_FRM].[R1].[F_FRM]").ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == s.Doc.ProjectId).ToListAsync().ConfigureAwait(true))
        {
            period.Reopen(DateTime.UtcNow.AddDays(1), "correction", DateTime.UtcNow);
        }

        // The numbers of the old version: 2 * 21 in both sheets; the reader is submitted with them.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE c SET ValueNumeric = 42 FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
             WHERE r.PeriodKey = {s.Doc.PeriodKey.Value} AND r.TableInstanceId IN ({changed.InstanceId}, {reader.InstanceId})
            """).ConfigureAwait(true);
        var sourceSheet = await db.SheetDefs.AsNoTracking()
            .Where(d => d.TemplateVersionId == s.Doc.TemplateVersionId && d.Code == "RDR").Select(d => d.Id).SingleAsync().ConfigureAwait(true);
        var submitted = new ApprovalState(s.Doc.DocumentId, sourceSheet, s.Doc.PeriodKey.Value);
        submitted.Submit(1, new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc));
        db.ApprovalStates.Add(submitted);
        await db.SaveChangesAsync().ConfigureAwait(true);

        using (var migrating = FailFirstEnqueue.StoppedQueueHost(sql, new FailFirstEnqueue.Plan(typeof(IRecalculationJob))))
        using (var migrator = await SignedInAsync(migrating, s.UserName).ConfigureAwait(true))
        using (var response = await PostAsync(migrator, s, "Safe", dryRun: false).ConfigureAwait(true))
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {migrating.ErrorsText}");
        }

        // Somebody approves while the recalculation is missing. Whether it is refused is not the question here.
        HttpStatusCode early;
        using (var waiting = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
        using (var approver = await SignedInAsync(waiting, s.UserName).ConfigureAwait(true))
        using (var response = await ApproveReaderAsync(approver).ConfigureAwait(true))
        {
            early = response.StatusCode;
        }

        // The queue works again: the real recalculation.
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var key = string.Create(CultureInfo.InvariantCulture, $"project{s.Doc.ProjectId}");
        foreach (var id in await db.RecalcOutbox.AsNoTracking()
                     .Where(i => i.DispatchedAt == null && i.DedupKey == key).Select(i => i.Id).ToListAsync().ConfigureAwait(true))
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IRecalcOutbox>()
                .DispatchNowAsync(new RecalcIntentRef(id), CancellationToken.None).ConfigureAwait(true);
        }

        await WaitRecalcSettledAsync(s).ConfigureAwait(true);
        if (early != HttpStatusCode.NoContent)
        {
            using var response = await ApproveReaderAsync(client).ConfigureAwait(true);
            Assert.True(
                response.StatusCode == HttpStatusCode.NoContent,
                $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        Assert.Equal(DocumentStatus.Approved, await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Doc.DocumentId && a.SheetDefId == reader.TargetSheetId).Select(a => a.Status).SingleAsync().ConfigureAwait(true));
        var numbers = (Read: await FormulaValuesAsync(db, s, changed).ConfigureAwait(true), Approved: await FormulaValuesAsync(db, s, reader).ConfigureAwait(true));
        Assert.True(
            numbers.Read.SequenceEqual([44m]) && numbers.Approved.SequenceEqual([44m]),
            $"early approval {early}; the sheet it reads: {string.Join(',', numbers.Read)}; approved: {string.Join(',', numbers.Approved)}");

        Task<HttpResponseMessage> ApproveReaderAsync(HttpClient http) => http.PostAsJsonAsync(
            new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/approve"), UriKind.Relative),
            new { sheetDefId = reader.TargetSheetId, periodKey = s.Doc.PeriodKey.Value, approved = true, reason = (string?)null });
    }
}
