// tests/Ecr.Infrastructure.Tests/Persistence/DocumentLockOrderDeadlockTests.Owner.cs
using System.Data.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class DocumentLockOrderDeadlockTests
{
    /// <summary>
    /// The owner of a document is changed while somebody has deleted the states of its sheets and wants the row of the document next, as the deletion
    /// of a draft does. So the change of the owner takes the states first as well. The builder makes user 1 the owner.
    /// </summary>
    /// <remarks>
    /// Mutation: lock the document before the states in <c>TransferDocumentOwnerHandler</c> - red with 1205. A save of the header is no such ring in
    /// a small table: it locks the states in the primary key, the count of the submitted sheets in <c>IX_ApprovalState_Document</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L1")]
    public async Task Change_of_the_owner_does_not_deadlock_with_the_deletion_of_the_states()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        await using var db = CreateContext();
        var (handler, newOwner) = await OwnerChangeAsync(db, doc.ProjectId);

        var outcome = await RunScenarioAsync(
            doc, Contender.StatesDeletedThenDocument, () => handler.HandleAsync(doc.DocumentId, new TransferDocumentOwnerRequest(newOwner), CancellationToken.None));

        AssertNoDeadlock(outcome);
        Assert.Equal(newOwner, await ScalarAsync<int>($"SELECT CreatedByUserId FROM doc.Document WHERE Id = {doc.DocumentId}"));
    }

    /// <summary>
    /// The owner of a document is changed and the document is deleted with its data at the same time. The change stops after it has the states of the
    /// sheets; the deletion starts and waits for it; then the change goes on. One of the two ends, the other sees the result.
    /// </summary>
    /// <remarks>
    /// The deletion takes the row of the document and then the states, the save of a header the other way round. So the change of the owner enters the
    /// structure of the document first, where it meets the deletion. Mutation: leave that out - red with 1205 as soon as the states come first.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L1")]
    public async Task Change_of_the_owner_does_not_deadlock_with_a_deletion_of_the_document()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var code = await ScalarAsync<string>($"SELECT BusinessKey FROM doc.Document WHERE Id = {doc.DocumentId}");
        await using (var seed = CreateContext())
        {
            seed.ApprovalStates.Add(new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value));
            await seed.SaveChangesAsync();
        }

        await using var purgeDb = CreateContext();
        await purgeDb.Database.OpenConnectionAsync();
        var purgeSpid = await SpidAsync((SqlConnection)purgeDb.Database.GetDbConnection());
        var purge = new PurgeDocumentHandler(
            new DocumentPurgeStore(purgeDb, new DocumentDeletionStore(purgeDb), EmptyGraph()), new SheetEditGate(purgeDb), PurgeAccess(doc.ProjectId),
            User(), new UnitOfWork(purgeDb), new AuditWriter(purgeDb), new FixedClock());
        await using var monitor = await OpenAsync();
        Task<Exception?>? deletion = null;
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString)
            .AddInterceptors(new AfterStatesLock(async () =>
            {
                deletion = Record.ExceptionAsync(() => Task.Run(
                    () => purge.HandleAsync(doc.DocumentId, new PurgeDocumentRequest(code, "Test"), CancellationToken.None)));
                _ = await WaitForAsync(async () => await WaitsForSomebodyAsync(monitor, purgeSpid) ? purgeSpid : null, () => deletion.IsCompleted);
            }))
            .Options);
        var (handler, newOwner) = await OwnerChangeAsync(db, doc.ProjectId);

        var changed = await Record.ExceptionAsync(
            () => handler.HandleAsync(doc.DocumentId, new TransferDocumentOwnerRequest(newOwner), CancellationToken.None).WaitAsync(Ceiling));

        Assert.True(deletion is not null, "The change of the owner took no states: the deletion did not start.");
        var deleted = await deletion!.WaitAsync(Ceiling);
        Assert.True(changed is null, $"The change of the owner: {changed}");
        Assert.True(deleted is null, $"The deletion of the document: {deleted}");
        Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.Document WHERE Id = {doc.DocumentId}"));
    }

    /// <summary>The real handler, and a new user who may own documents of the project. User 1 is the owner now, as the builder made it.</summary>
    private async Task<(TransferDocumentOwnerHandler Handler, int NewOwner)> OwnerChangeAsync(EcrDbContext db, int projectId)
    {
        int newOwner;
        await using (var arrange = CreateContext())
        {
            var name = $"owner_{Guid.NewGuid():N}"[..20];
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword("not-a-real-hash");
            arrange.Users.Add(user);
            await arrange.SaveChangesAsync();
            newOwner = user.Id;
        }

        var access = Substitute.For<IAccessDecisionService>();
        foreach (var userId in new[] { UserId, newOwner })
        {
            access.BuildProfileAsync(userId, Arg.Any<CancellationToken>()).Returns(
                new AccessBuilder { UserId = userId }
                    .Permission(ListDocumentsHandler.Permission)
                    .Grant(ResourceKind.Project, projectId, GrantLevel.Write)
                    .Build());
        }

        return (
            new TransferDocumentOwnerHandler(
                new EditAssignmentManagementStore(db), access, new UnitOfWork(db), new AuditWriter(db), User(), new FixedClock(),
                new SheetEditGate(db), new OwnerStandInStore(db)),
            newOwner);
    }

    /// <summary>Runs once, when the command that locks the states of the sheets has been answered.</summary>
    private sealed class AfterStatesLock(Func<Task> then) : DbCommandInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (!_done && command.CommandText.Contains("wf.ApprovalState WITH (UPDLOCK, HOLDLOCK)", StringComparison.Ordinal))
            {
                _done = true;
                await then();
            }

            return result;
        }
    }
}
