using System.Net;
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
/// The number itself after the deletion of a source document (only a draft that never was in a workflow can be deleted): the
/// recalculation of its dependents cannot be queued, and somebody approves the submitted sheet that reads the dependent one.
/// </summary>
public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    [Theory]
    [InlineData(DocumentSourceState.ApprovedOnly, false)]
    [InlineData(DocumentSourceState.Any, false)]
    [InlineData(DocumentSourceState.ApprovedOnly, true)]
    [InlineData(DocumentSourceState.Any, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Approved_dependent_after_the_deletion_of_the_source_when_the_queue_failed(DocumentSourceState state, bool replaced)
    {
        var s = await ArrangeAsync(zeroWithoutData: true).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        var roleId = await (
                from u in db.Users where u.UserName == s.UserName
                join a in db.RoleAssignments on u.Id equals a.UserId
                select a.RoleId).SingleAsync().ConfigureAwait(true);
        db.RolePermissions.Add(new RolePermission(roleId, "Document.Delete"));
        await db.ResourceGrants.Where(g => g.RoleId == roleId)
            .ExecuteUpdateAsync(g => g.SetProperty(x => x.Level, GrantLevel.Manage)).ConfigureAwait(true);
        await db.SaveChangesAsync().ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox").ConfigureAwait(true);

        using (var app = new EcrApiFactory(sql))
        using (var client = await SignInAsync(app, s.UserName).ConfigureAwait(true))
        {
            await db.Templates.Where(t => t.Id == s.SourceTemplateId).ExecuteUpdateAsync(t => t
                .SetProperty(x => x.SourceState, state)
                .SetProperty(x => x.SourcePolicy, DocumentSourcePolicy.Warn)).ConfigureAwait(true);
            await PatchAsync(app, client, s, 0.81m).ConfigureAwait(true);
            await FullAsync(app).ConfigureAwait(true);
            await ExpectConsumerAsync(app, s, state == DocumentSourceState.Any ? 0.81m : 0m).ConfigureAwait(true);
            var submitted = new ApprovalState(s.Consumer.DocumentId, s.Reader!.SheetDefId, PeriodKeyValue);
            submitted.Submit(5, DateTime.UtcNow);
            db.ApprovalStates.Add(submitted);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var before = await ReaderNumberAsync().ConfigureAwait(true);
        var plan = new FailFirstEnqueue.Plan(typeof(IRegistryImpactRecalculationJob));
        HttpStatusCode early;
        string refusal;
        using (var failing = FailFirstEnqueue.StoppedQueueHost(sql, plan))
        using (var client = await SignInAsync(failing, s.UserName).ConfigureAwait(true))
        {
            await ExpectAsync(failing, HttpStatusCode.NoContent, client.DeleteAsync(
                new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Source.DocumentId}"), UriKind.Relative))).ConfigureAwait(true);
            if (replaced)
            {
                await AddEmptySourceDocumentAsync(db, s).ConfigureAwait(true);
            }

            using var response = await ApproveAsync(client, s.Consumer, s.Reader!.SheetDefId).ConfigureAwait(true);
            early = response.StatusCode;
            refusal = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        }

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
            using var response = await ApproveAsync(again, s.Consumer, s.Reader!.SheetDefId).ConfigureAwait(true);
            refusal += $"\nlate {response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}";
        }

        await FullAsync(healed).ConfigureAwait(true);
        var approved = await ReaderNumberAsync().ConfigureAwait(true);
        var read = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == s.Consumer.RowIds[0] && c.ColumnDefId == s.ConsumerColumnId)
            .Select(c => c.ValueNumeric).SingleAsync().ConfigureAwait(true);
        var status = await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Consumer.DocumentId).Select(a => a.Status).SingleAsync().ConfigureAwait(true);
        var summary = FormattableString.Invariant(
            $"failed enqueues {plan.Failures}; early approval {early}; sheet {status}; before {before}; approved {approved}; the sheet it reads {read}; full recalculation 0\n{refusal}");
        if (replaced && state == DocumentSourceState.Any)
        {
            Assert.True(status == DocumentStatus.Approved && approved == 0m && read == 0m, summary);
            Assert.True(plan.Failures == 1 && early == HttpStatusCode.UnprocessableEntity, summary);
            Assert.Contains("err.ECR-SUB-4221.sourceCascadePending", refusal, StringComparison.Ordinal);
        }
        else if (replaced)
        {
            // Only an approved month is read, and a document that was in a workflow cannot be deleted: the deletion changes no number.
            Assert.True(status == DocumentStatus.Submitted && before == 0m && approved == 0m && read == 0m, summary);
            Assert.Contains("err.ECR-SUB-4221.sourceMonthNotApproved", refusal, StringComparison.Ordinal);
        }
        else
        {
            // The project has no source document: another rule refuses the approval and says what to do, before and after.
            Assert.True(status == DocumentStatus.Submitted && early == HttpStatusCode.UnprocessableEntity, summary);
            Assert.Contains("err.ECR-SUB-4221.sourceProjectMissing", refusal, StringComparison.Ordinal);
        }

        Task<decimal?> ReaderNumberAsync() => db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == s.Reader!.RowId && c.ColumnDefId == s.Reader.ColumnDefId)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync();

        async Task FullAsync(EcrApiFactory app)
        {
            await SettledAsync(db, s).ConfigureAwait(true);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<ICalculationTrigger>()
                    .RequestAsync(s.Consumer.DocumentId, s.Consumer.PeriodKey, CancellationToken.None).ConfigureAwait(true);
            }

            await SettledAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>A new source document of the project, without numbers yet (its creation queues nothing).</summary>
    private async Task AddEmptySourceDocumentAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, Scenario s)
    {
        var tableId = await db.ColumnDefs.Where(c => c.Id == s.MonthColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var document = new Document(s.Source.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow);
        db.Documents.Add(document);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var loader = new Ecr.Infrastructure.Persistence.BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(s.Source.PeriodKey, instance, document.Id, tableId, DateTime.UtcNow));
        db.TableRows.Add(new TableRow(s.Source.PeriodKey, row, instance, RowKey.Create(s.SourceRowKey), 1, DateTime.UtcNow));
        db.DocumentSheets.Add(new DocumentSheet(document.Id, s.Source.SheetDefId));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
