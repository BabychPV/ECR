// tests/Ecr.Infrastructure.Tests/Persistence/DocumentLockOrderDeadlockTests.Purge.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A move of a project to another version takes the row of the project and then the structure of its documents. A deletion of a document, and
/// each portion of a deletion of a large project, takes them in the same order.
/// </summary>
/// <remarks>
/// The move is the real pair of locks (<c>LockProjectVersionAsync</c>, then <c>EnterStructureAsync</c> alone) with <c>DEADLOCK_PRIORITY HIGH</c>:
/// in a ring the deletion is the victim. It starts when the deletion has the structure of its first document and the deletion goes on only when
/// the move waits for it, whichever of the two locks that is.
/// </remarks>
public sealed partial class DocumentLockOrderDeadlockTests
{
    /// <summary>One document more than a portion holds, so that the project is deleted in portions.</summary>
    private const int DocumentsOfTwoPortions = PurgeProjectHandler.PortionMaxDocuments + 1;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L2")]
    public async Task Deletion_of_a_document_with_its_data_does_not_deadlock_with_a_move_of_the_project()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var code = await ScalarAsync<string>($"SELECT BusinessKey FROM doc.Document WHERE Id = {doc.DocumentId}");

        await using var db = CreateContext();
        await using var move = new Move(this, doc.ProjectId, doc.DocumentId);
        var handler = new PurgeDocumentHandler(
            new DocumentPurgeStore(db, new DocumentDeletionStore(db), EmptyGraph()), move.Gate(db), PurgeAccess(doc.ProjectId), User(),
            new UnitOfWork(db), new AuditWriter(db), new FixedClock());

        var error = await Record.ExceptionAsync(
            () => handler.HandleAsync(doc.DocumentId, new PurgeDocumentRequest(code, "Test"), CancellationToken.None).WaitAsync(Ceiling));

        Assert.True(error is null, $"The deletion of the document: {error}");
        Assert.True(await move.EndedAsync() is null, $"The move of the project: {await move.EndedAsync()}");
        Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.Document WHERE Id = {doc.DocumentId}"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D-L2")]
    public async Task A_portion_of_a_deleted_project_does_not_deadlock_with_a_move_of_the_project()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var code = await ScalarAsync<string>($"SELECT Code FROM doc.Project WHERE Id = {doc.ProjectId}");
        await using (var arrange = CreateContext())
        {
            var tag = Guid.NewGuid().ToString("N")[..8];
            arrange.Documents.AddRange(
                Enumerable.Range(1, DocumentsOfTwoPortions - 1).Select(i => new Document(doc.ProjectId, $"LO{tag}{i}", 1, new FixedClock().UtcNow)));
            await arrange.SaveChangesAsync();
        }

        await using var db = CreateContext();
        await using var move = new Move(this, doc.ProjectId, doc.DocumentId);
        var projects = new ProjectStore(db);
        var handler = new PurgeProjectHandler(
            new ProjectPurgeStore(db, new DocumentDeletionStore(db), projects, EmptyGraph()), move.Gate(db), PurgeAccess(doc.ProjectId), User(),
            new UnitOfWork(db), new AuditWriter(db), new FixedClock(), projects);

        var error = await Record.ExceptionAsync(
            () => handler.HandleAsync(doc.ProjectId, new PurgeProjectRequest(code, "Test"), CancellationToken.None).WaitAsync(Ceiling));

        Assert.True(error is null, $"The deletion of the project: {error}");
        Assert.True(await move.EndedAsync() is null, $"The move of the project: {await move.EndedAsync()}");
        Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.Project WHERE Id = {doc.ProjectId}"));
    }

    private static IAccessDecisionService PurgeAccess(int projectId)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = UserId }
                .Permission(PurgeProjectHandler.Permission)
                .Grant(ResourceKind.Project, projectId, GrantLevel.Read)
                .Build());
        return access;
    }

    private static IDependencyGraphProvider EmptyGraph()
    {
        var snapshot = new DependencyGraphSnapshot("test", [], [], [], [], [], []);
        var graph = Substitute.For<IDependencyGraphProvider>();
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        graph.GetFreshAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        return graph;
    }

    private static async Task<bool> WaitsForSomebodyAsync(SqlConnection monitor, short waiter)
    {
        await using var command = monitor.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE session_id = @w AND blocking_session_id IS NOT NULL AND blocking_session_id <> @w";
        command.Parameters.AddWithValue("@w", waiter);
        return (int)(await command.ExecuteScalarAsync())! > 0;
    }

    /// <summary>The locks of a move of a project, on a connection of its own.</summary>
    private sealed class Move(DocumentLockOrderDeadlockTests owner, int projectId, long documentId) : IAsyncDisposable
    {
        private readonly EcrDbContext _db = owner.CreateContext();
        private Task<Exception?>? _run;

        /// <summary>The real gate; the first document whose structure is taken alone starts the move.</summary>
        public ISheetEditGate Gate(EcrDbContext db)
        {
            var real = new SheetEditGate(db);
            var gate = Substitute.For<ISheetEditGate>();
            gate.EnterStructureAsync(Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                var entered = await real.EnterStructureAsync(call.ArgAt<long>(0), call.ArgAt<bool>(1), call.ArgAt<CancellationToken>(2));
                if (_run is null)
                {
                    await StartAsync();
                }

                return entered;
            });
            return gate;
        }

        /// <summary>What the move ended with; <c>null</c> - as it should.</summary>
        public async Task<Exception?> EndedAsync()
        {
            Assert.True(_run is not null, "The deletion took no structure lock: the move did not start.");
            return await _run!.WaitAsync(Ceiling);
        }

        public async ValueTask DisposeAsync()
        {
            if (_run is not null)
            {
                await _run.WaitAsync(Ceiling);
            }

            await _db.DisposeAsync();
        }

        private async Task StartAsync()
        {
            await using var monitor = await owner.OpenAsync();
            await _db.Database.OpenConnectionAsync();
            var spid = await SpidAsync((SqlConnection)_db.Database.GetDbConnection());
            _run = Record.ExceptionAsync(() => Task.Run(LockAsync));
            _ = await WaitForAsync(
                async () => await WaitsForSomebodyAsync(monitor, spid) ? spid : null, () => _run.IsCompleted);
            Assert.False(_run.IsCompleted, "The move did not have to wait for the deletion.");
        }

        private async Task LockAsync()
        {
            await using var transaction = await _db.Database.BeginTransactionAsync();
            await ExecAsync((SqlConnection)_db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), "SET DEADLOCK_PRIORITY HIGH;");
            _ = await new DocumentVersionMigrationStore(_db).LockProjectVersionAsync(projectId, CancellationToken.None);
            _ = await new SheetEditGate(_db).EnterStructureAsync(documentId, exclusive: true, CancellationToken.None);
            await transaction.CommitAsync();
        }
    }
}
