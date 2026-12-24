using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number itself: the source sheet is returned, corrected and approved again, and the recalculation of its dependents cannot be
/// queued. Somebody approves the submitted dependent meanwhile. When the queue works again, the approved number is the corrected one.
/// </summary>
/// <remarks>
/// Red before the fix only for the sheet that reads the other sheet: it was approved with 0 and kept it. The approval calculates the
/// formulas of its own sheet, so a sheet that reads the source itself was right even then.
/// </remarks>
public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    [Theory]
    [InlineData("the sheet that reads the source")]
    [InlineData("a sheet that reads that sheet")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Approved_dependent_shows_the_corrected_source_when_the_queue_failed_after_the_approval_of_the_source(string sheet)
    {
        var s = await ArrangeAsync(zeroWithoutData: true).ConfigureAwait(true);
        var (sheetDefId, rowId, columnId) = sheet.StartsWith("a sheet", StringComparison.Ordinal)
            ? (s.Reader!.SheetDefId, s.Reader.RowId, s.Reader.ColumnDefId)
            : (s.Consumer.SheetDefId, s.Consumer.RowIds[0], s.ConsumerColumnId);
        await using var db = s.Builder.CreateContext();
        var roleId = await (
                from u in db.Users where u.UserName == s.UserName
                join a in db.RoleAssignments on u.Id equals a.UserId
                select a.RoleId).SingleAsync().ConfigureAwait(true);
        db.RolePermissions.Add(new RolePermission(roleId, "Document.Reopen"));
        await db.ResourceGrants.Where(g => g.RoleId == roleId)
            .ExecuteUpdateAsync(g => g.SetProperty(x => x.Level, GrantLevel.Manage)).ConfigureAwait(true);
        await db.SaveChangesAsync().ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox").ConfigureAwait(true);

        using (var app = new EcrApiFactory(sql))
        using (var client = await SignInAsync(app, s.UserName).ConfigureAwait(true))
        {
            await PatchAsync(app, client, s, 0.81m).ConfigureAwait(true);
            await ExpectConsumerAsync(app, s, 0.81m).ConfigureAwait(true);

            // From now on only an approved source is read. The source is approved, the dependent is submitted with 0.81.
            await db.Templates.Where(t => t.Id == s.SourceTemplateId).ExecuteUpdateAsync(t => t
                .SetProperty(x => x.SourceState, DocumentSourceState.ApprovedOnly)
                .SetProperty(x => x.SourcePolicy, DocumentSourcePolicy.Warn)).ConfigureAwait(true);
            var at = DateTime.UtcNow;
            var source = new ApprovalState(s.Source.DocumentId, s.Source.SheetDefId, PeriodKeyValue);
            source.Submit(5, at);
            source.Approve(6, at);
            var dependent = new ApprovalState(s.Consumer.DocumentId, sheetDefId, PeriodKeyValue);
            dependent.Submit(5, at);
            db.ApprovalStates.AddRange(source, dependent);
            await db.SaveChangesAsync().ConfigureAwait(true);

            // Returned and corrected: the submitted dependent is recalculated without data.
            await ExpectAsync(app, HttpStatusCode.NoContent, WorkflowAsync(client, s.Source, "reopen", new
            {
                sheetDefId = s.Source.SheetDefId, periodKey = PeriodKeyValue, reason = "correction",
            })).ConfigureAwait(true);
            await ExpectConsumerAsync(app, s, 0m).ConfigureAwait(true);
            await PatchAsync(app, client, s, 0.95m).ConfigureAwait(true);
            await db.ApprovalStates.Where(a => a.DocumentId == s.Source.DocumentId)
                .ExecuteUpdateAsync(a => a.SetProperty(x => x.Status, DocumentStatus.Submitted)).ConfigureAwait(true);
            await SettledAsync(db, s).ConfigureAwait(true);
        }

        // The source is approved again, and its recalculation cannot be queued; then somebody approves the dependent.
        var plan = new FailFirstEnqueue.Plan(typeof(IRegistryImpactRecalculationJob));
        HttpStatusCode early;
        using (var failing = FailFirstEnqueue.StoppedQueueHost(sql, plan))
        using (var client = await SignInAsync(failing, s.UserName).ConfigureAwait(true))
        {
            await ExpectAsync(failing, HttpStatusCode.NoContent, ApproveAsync(client, s.Source)).ConfigureAwait(true);
            Assert.Equal(1, plan.Failures);
            using var response = await ApproveAsync(client, s.Consumer, sheetDefId).ConfigureAwait(true);
            early = response.StatusCode;
        }

        // The queue works again: the real recalculation.
        using var healed = new EcrApiFactory(sql);
        using var again = await SignInAsync(healed, s.UserName).ConfigureAwait(true);
        foreach (var id in await db.RecalcOutbox.AsNoTracking().Where(i => i.DispatchedAt == null).Select(i => i.Id).ToListAsync().ConfigureAwait(true))
        {
            await using var scope = healed.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IRecalcOutbox>()
                .DispatchNowAsync(new RecalcIntentRef(id), CancellationToken.None).ConfigureAwait(true);
        }

        await SettledAsync(db, s).ConfigureAwait(true);
        if (early != HttpStatusCode.NoContent)
        {
            await ExpectAsync(healed, HttpStatusCode.NoContent, ApproveAsync(again, s.Consumer, sheetDefId)).ConfigureAwait(true);
        }

        var approved = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == rowId && c.ColumnDefId == columnId)
            .Select(c => c.ValueNumeric).SingleAsync().ConfigureAwait(true);
        var status = await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Consumer.DocumentId).Select(a => a.Status).SingleAsync().ConfigureAwait(true);
        Assert.True(
            status == DocumentStatus.Approved && approved == 0.95m,
            $"early approval {early}; the source holds 0.95; the dependent is {status} with {approved}");
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, TestDocument document, int? sheetDefId = null)
        => WorkflowAsync(
            client, document, "approve", new { sheetDefId = sheetDefId ?? document.SheetDefId, periodKey = PeriodKeyValue, approved = true });

    /// <summary>A second sheet of the dependent document: its only number is the one of the first sheet, which reads the source.</summary>
    private sealed record ReaderSheet(int SheetDefId, int ColumnDefId, long RowId);

    private async Task<ReaderSheet> AddReaderSheetAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, TestDocument consumer)
    {
        var tableCode = await db.TableDefs.Where(t => t.Id == consumer.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var rowKey = await db.TableRows.Where(r => r.Id == consumer.RowIds[0]).Select(r => r.RowKeyValue).FirstAsync().ConfigureAwait(false);
        var sheet = new SheetDef(consumer.TemplateVersionId, EcrCode.Create("RDR"), Name("RDR"), 90);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(sheet.Id, EcrCode.Create("T_RDR"), Name("T_RDR"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var column = new ColumnDef(table.Id, EcrCode.Create("F_RDR"), Name("F_RDR"), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item));
        await db.SaveChangesAsync().ConfigureAwait(false);
        var formula = new FormulaDef(
            table.Id, FormulaScope.Column, $"[{consumer.SheetCode}].[{tableCode}].[{rowKey}].[DENS]", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);

        var loader = new Ecr.Infrastructure.Persistence.BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(PeriodKeyValue);
        db.TableInstances.Add(new TableInstance(key, instance, consumer.DocumentId, table.Id, DateTime.UtcNow));
        db.TableRows.Add(new TableRow(key, row, instance, RowKey.Create("R1"), 1, DateTime.UtcNow));
        db.DocumentSheets.Add(new DocumentSheet(consumer.DocumentId, sheet.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return new ReaderSheet(sheet.Id, column.Id, row);
    }

    private static Task<HttpResponseMessage> WorkflowAsync(HttpClient client, TestDocument document, string action, object body)
        => client.PostAsJsonAsync(new Uri(FormattableString.Invariant($"/api/v1/documents/{document.DocumentId}/{action}"), UriKind.Relative), body);

    /// <summary>Waits until no job of the two documents or of the source template is alive for two seconds.</summary>
    private static async Task SettledAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, Scenario s)
    {
        var (source, consumer, impact) = ($"%~doc{s.Source.DocumentId}-%", $"%~doc{s.Consumer.DocumentId}-%", $"%~src-t{s.SourceTemplateId}-%");
        var until = DateTime.UtcNow + Deadline;
        for (var quiet = 0; quiet < 8 && DateTime.UtcNow < until;)
        {
            await Task.Delay(250).ConfigureAwait(false);
            var live = await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM itg.JobProgress
                 WHERE [State] IN (N'Queued', N'Running') AND (JobId LIKE {source} OR JobId LIKE {consumer} OR JobId LIKE {impact})
                """).SingleAsync().ConfigureAwait(false);
            quiet = live == 0 ? quiet + 1 : 0;
        }
    }
}
