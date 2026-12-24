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
using NSubstitute;
using NSubstitute.ExceptionExtensions;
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
        await AllowDeletionAsync(db, s.UserName).ConfigureAwait(true);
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
            Assert.True(early == HttpStatusCode.UnprocessableEntity, summary);
            Assert.Contains("err.ECR-SUB-4221.ownRecalculationPending", refusal, StringComparison.Ordinal);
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

    /// <summary>
    /// Who reads the source document cannot be found out: nothing is deleted, nothing is queued, and the person gets a text with its key
    /// and a correlation id instead of a raw exception.
    /// </summary>
    [Theory]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, "err.ECR-SYS-0503.databaseBusy")]
    [InlineData(false, HttpStatusCode.InternalServerError, "err.ECR-SYS-0500.contactAdmin")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failed_read_of_the_readers_deletes_nothing_and_answers_with_a_text(bool transient, HttpStatusCode status, string key)
    {
        var s = await ArrangeAsync(zeroWithoutData: true).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        await AllowDeletionAsync(db, s.UserName).ConfigureAwait(true);
        await db.Templates.Where(t => t.Id == s.SourceTemplateId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.SourceState, DocumentSourceState.Any)).ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox").ConfigureAwait(true);
        var cells = await CellsAsync().ConfigureAwait(true);

        var host = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
        var stopped = host.ExtraServices!;
        using var app = new EcrApiFactory(sql)
        {
            Settings = host.Settings,
            ExtraServices = services =>
            {
                stopped(services);
                var graph = Substitute.For<IDependencyGraphProvider>();
                graph.GetAsync(Arg.Any<CancellationToken>()).ThrowsAsync(
                    transient ? new Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException("injected: secret detail") : new InvalidOperationException("injected: secret detail"));
                services.AddSingleton(graph);
            },
        };
        host.Dispose();
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await client.DeleteAsync(
            new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Source.DocumentId}"), UriKind.Relative)).ConfigureAwait(true);

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == status, body);
        Assert.Contains(key, body, StringComparison.Ordinal);
        Assert.Contains("correlationId", body, StringComparison.Ordinal);
        Assert.DoesNotContain("injected", body, StringComparison.Ordinal);
        Assert.True(await db.Documents.AnyAsync(d => d.Id == s.Source.DocumentId).ConfigureAwait(true));
        Assert.Equal(cells, await CellsAsync().ConfigureAwait(true));
        Assert.False(await db.RecalcOutbox.AnyAsync().ConfigureAwait(true));

        Task<int> CellsAsync() => (
            from i in db.TableInstances where i.DocumentId == s.Source.DocumentId
            join r in db.TableRows on i.Id equals r.TableInstanceId
            join c in db.CellValues on r.Id equals c.TableRowId
            select c).CountAsync();
    }

    private static async Task AllowDeletionAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, string userName)
    {
        var roleId = await (
                from u in db.Users where u.UserName == userName
                join a in db.RoleAssignments on u.Id equals a.UserId
                select a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(roleId, "Document.Delete"));
        await db.ResourceGrants.Where(g => g.RoleId == roleId)
            .ExecuteUpdateAsync(g => g.SetProperty(x => x.Level, GrantLevel.Manage)).ConfigureAwait(false);
        await db.SaveChangesAsync().ConfigureAwait(false);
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
