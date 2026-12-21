// tests/Ecr.Infrastructure.Tests/Jobs/ProjectRunDeletedDocumentTests.cs
using System.Data.Common;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-data-integrity-invariants G2 (human 20.12: calculated numbers are either correct or absent): a PROJECT run that keeps
/// writing results for a document deleted meanwhile must not leave them as current numbers of a document that no longer exists.
/// </summary>
/// <remarks>
/// Mutation proof (run locally, not committed): drop the G2 delete in <c>CalculationResultStore.SwitchCurrentRunAsync</c> -
/// the count below is 2 instead of 0.
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectRunDeletedDocumentTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = DateTime.UtcNow;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Deleting_a_document_while_a_project_run_calculates_it_leaves_no_orphan_numbers()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(documentId: null, world.Period, Now.AddHours(-2));
        await world.ResultAsync(run, world.RowKeys[0]);

        await using (var db = sql.CreateContext())
        {
            await new DocumentDeletionStore(db).DeleteAsync(world.Doc.DocumentId, CancellationToken.None);
        }

        // The run keeps writing the batch it already calculated for the deleted document, then switches.
        await world.ResultAsync(run, world.RowKeys[1]);
        await world.ResultAsync(run, world.RowKeys[2]);
        Assert.Null(await world.CompleteAsync(run, Now.AddHours(-1)));

        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(run));
        Assert.Equal(0, await world.CountAsync($"SELECT COUNT(*) FROM calc.CalculationResult WHERE PeriodKey = {world.Period} AND DocumentId = {world.Doc.DocumentId};"));
    }

    /// <summary>
    /// The race from the L review: the deletion transaction is held open AFTER it deleted the document's results and
    /// BEFORE it deletes the document row; meanwhile the run writes more rows for that document and switches. The switch
    /// must wait for the deletion and then drop those rows.
    /// </summary>
    /// <remarks>
    /// Mutation proof (run locally, not committed), each half separately: (1) no UPDLOCK/HOLDLOCK document lock in the switch
    /// - red (orphans); (2) no document lock at the start of <c>DocumentDeletionStore.DeleteAsync</c> - red (orphans).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Project_run_switching_while_the_document_deletion_is_still_open_leaves_no_orphan_numbers()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(documentId: null, world.Period, Now.AddHours(-2));

        var pause = new PauseBeforeApprovalDelete();
        Task<Exception?>? switching = null;
        await using (var db = sql.CreateContext(pause))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var deleting = new DocumentDeletionStore(db).DeleteAsync(world.Doc.DocumentId, CancellationToken.None);
            await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // Inside the window (results of the document already deleted, the document row not yet): the run writes its whole
            // batch for the document - none of these rows is locked by the deletion, so nothing but the document lock orders them.
            await world.FullResultsAsync(run);
            switching = Task.Run(() => world.CompleteAsync(run, Now.AddHours(-1)));
            await Task.WhenAny(switching, Task.Delay(TimeSpan.FromSeconds(3)));

            pause.Release.SetResult();
            await deleting;
            await tx.CommitAsync();
        }

        Assert.Null(await switching.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(run));
        Assert.Equal(0, await world.CountAsync($"SELECT COUNT(*) FROM calc.CalculationResult WHERE PeriodKey = {world.Period} AND DocumentId = {world.Doc.DocumentId};"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Project_run_keeps_the_numbers_of_documents_that_still_exist()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(documentId: null, world.Period, Now.AddHours(-2));
        await world.FullResultsAsync(run);
        Assert.Null(await world.CompleteAsync(run, Now.AddHours(-1)));

        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(run));
        Assert.Equal(world.RowKeys.Count, await world.CountAsync($"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {run};"));
    }

    /// <summary>Holds the deletion right before it deletes approval states - after results, before the document row.</summary>
    private sealed class PauseBeforeApprovalDelete : DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Reached.Task.IsCompleted
                && command.CommandText.Contains("DELETE", StringComparison.Ordinal)
                && command.CommandText.Contains("[ApprovalState]", StringComparison.Ordinal))
            {
                Reached.TrySetResult();
                await Release.Task.ConfigureAwait(false);
            }

            return result;
        }
    }
}
