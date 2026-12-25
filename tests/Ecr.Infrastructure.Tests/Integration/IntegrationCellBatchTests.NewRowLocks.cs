// tests/Ecr.Infrastructure.Tests/Integration/IntegrationCellBatchTests.NewRowLocks.cs
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Integration;

/// <summary>fx-permit-rows-year-locks: the locks of rows that a collection adds to sheets kept once a year.</summary>
public sealed partial class IntegrationCellBatchTests
{
    private const string NewRow = "COLLECTED";

    /// <summary>
    /// Two tables of one document in one batch: the months of both are locked in one call, in the order of all writers. One table after
    /// the other, the second would come back to an earlier month.
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-permit-rows-year-locks")]
    public async Task Tables_of_one_document_take_their_locks_in_one_call()
    {
        var arranged = await ArrangeAsync([Case.Routed]);
        try
        {
            var chain = arranged.Stands[0].Chain;
            await RowsMayBeAddedAsync(arranged);
            var owner = Convert.ToInt64(
                await ScalarAsync($"SELECT Id FROM doc.TableInstance WHERE DocumentId = {chain.DocumentId} AND PeriodKey = {OwnerPeriod}"),
                CultureInfo.InvariantCulture);
            var calls = new List<string>();
            await using var provider = BuildProvider(calls: calls);
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);

            var outcomes = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationBatchAsync(
                [
                    new(chain.DocumentId, chain.TableInstanceId, chain.PeriodKey, [new(NewRow, chain.ColumnDefIds[1], 11m)]),
                    new(chain.DocumentId, owner, new PeriodKey(OwnerPeriod), [new($"{NewRow}2", chain.ColumnDefIds[1], 12m)]),
                ],
                CancellationToken.None);

            Assert.All(outcomes, o => Assert.True(o.Written?.Applied == 1, $"{o.Written?.Applied}; {o.Refusal?.Message}"));
            Assert.Equal(["EnterSheetsWithRowsAsync"], calls);
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    /// <summary>One new row in each of many documents: what the locks of the months cost.</summary>
    [Fact]
    [Trait("Requirement", "fx-permit-rows-year-locks")]
    public async Task New_rows_of_many_documents_cost_one_lock_call_per_document()
    {
        const int Documents = 200;
        var arranged = await ArrangeAsync([.. Enumerable.Repeat(Case.Routed, Documents)]);
        try
        {
            await RowsMayBeAddedAsync(arranged);
            var all = new CommandTally();
            var locking = new CommandTally();
            var journal = new CommandTally();
            using var counter = new SqlClientCommandCounter(all);

            // The insert into the journal takes the lock of its document in the same command (JournalOrder): shared, without a wait and without a
            // round trip of its own. It is counted apart.
            const string OfJournal = "ecr:journal:";
            using var lockCounter = new SqlClientCommandCounter(
                locking, c => c.CommandText.Contains("sp_getapplock", StringComparison.Ordinal)
                              && !c.CommandText.Contains(OfJournal, StringComparison.Ordinal));
            using var journalCounter = new SqlClientCommandCounter(journal, c => c.CommandText.Contains(OfJournal, StringComparison.Ordinal));
            await using var provider = BuildProvider();
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            var measured = string.Empty;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                all.Reset();
                locking.Reset();
                journal.Reset();
                var clock = Stopwatch.StartNew();
                var outcomes = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationBatchAsync(
                    [
                        .. arranged.Stands.Select(s => new IntegrationInstanceWrite(
                            s.Chain.DocumentId, s.Chain.TableInstanceId, s.Chain.PeriodKey, [new(NewRow, s.Chain.ColumnDefIds[1], 11m)])),
                    ],
                    CancellationToken.None);
                var elapsed = clock.ElapsedMilliseconds;
                var (commands, lockCommands, journalCommands) = (all.Snapshot().Total, locking.Snapshot().Total, journal.Snapshot().Total);
                Assert.All(outcomes, o => Assert.True(o.Written?.Applied == 1, $"{o.Written?.Applied}; {o.Refusal?.Message}"));

                // The locks are held to the end of the transaction.
                var held = await db.Database
                    .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_session_id = @@SPID")
                    .SingleAsync();
                var waited = await db.Database
                    .SqlQuery<long>($"SELECT ISNULL(SUM(wait_time_ms), 0) AS Value FROM sys.dm_exec_session_wait_stats WHERE session_id = @@SPID AND wait_type LIKE 'LCK%'")
                    .SingleAsync();
                var memory = await db.Database
                    .SqlQuery<long>($"SELECT ISNULL(SUM(pages_kb), 0) AS Value FROM sys.dm_os_memory_clerks WHERE type = 'OBJECTSTORE_LOCK_MANAGER'")
                    .SingleAsync();
                measured = $"NEW ROWS {Documents} documents: {commands} commands, {lockCommands} of them lock, {journalCommands} write the journal, {held} application locks, "
                    + $"{elapsed} ms, waited for locks {waited} ms, lock memory of the server {memory} KB";
                Console.WriteLine(measured);
                Assert.True(lockCommands <= (2 * Documents) + 10, measured);   // the structure and the sheets of each document
                Assert.True(journalCommands is > 0 and <= Documents + 1, measured);   // one for each document and one for the marks of the whole batch
                await transaction.RollbackAsync();
            });
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    private async Task RowsMayBeAddedAsync(Arranged arranged)
    {
        var tables = string.Join(',', arranged.Stands.Select(s => s.Chain.TableDefId));
        await ExecuteAsync($"UPDATE cfg.TableDef SET RowMode = {(byte)TableRowMode.Mixed} WHERE Id IN ({tables})");
    }
}
