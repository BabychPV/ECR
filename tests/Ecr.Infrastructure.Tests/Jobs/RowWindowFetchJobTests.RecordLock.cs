// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.RecordLock.cs
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What the records of the row windows cost and hold, with one row and with fifty.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// One run at a time per table holds only the records themselves: one command to wait, one to look at what others have left, one to take the old records off and one for all new ones; nothing of the document
    /// or of its approval is locked, and a person's edit of the same row goes through while it is held.
    /// </summary>
    /// <remarks>Mutation: read or write a cell inside the transaction of the records (a table of <c>doc</c> among the locks).</remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Records_of_the_rows_are_held_briefly_and_keep_no_person_waiting(int rows)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        for (var row = 1; row <= rows; row++)
        {
            await AddRowAsync(stand, string.Create(CultureInfo.InvariantCulture, $"R{row}"), LocalStart, LocalEnd);
        }

        // The first pass compiles the queries and leaves records the measured pass takes off.
        await RunAsync(stand, new FakeWindowSource(Result(null, percentGood: 0m)));

        IReadOnlyList<string> locks = [];
        var edit = Stopwatch.StartNew();
        var watch = new RecordWatch(async session =>
        {
            locks = await LocksOfAsync(session);
            edit.Restart();
            await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, 42m)).WaitAsync(TimeSpan.FromSeconds(20));
            edit.Stop();
        });
        await RunWatchedAsync(stand, watch, Now.AddDays(1));

        output.WriteLine($"{rows} row(s): {watch.Commands} command(s) for the records, held {watch.Held.TotalMilliseconds:F1} ms, "
            + $"a person's edit meanwhile {edit.ElapsedMilliseconds} ms, locks: {string.Join("; ", locks)}");

        // The lock, what other runs have written, the old records, the new ones: no command follows the number of rows.
        Assert.Equal(4, watch.Commands);
        Assert.Contains(locks, l => l.Contains("ext.RowWindowValue", StringComparison.Ordinal));
        Assert.DoesNotContain(locks, l => l.Contains(" doc.", StringComparison.Ordinal) || l.Contains(" wf.", StringComparison.Ordinal));
        Assert.Equal(42m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Equal(rows, (await ValuesAsync(stand)).Count(v => v.IsCurrent));
    }

    private async Task RunWatchedAsync(Stand stand, RecordWatch watch, DateTime now)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(now);
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>(services.GetRequiredService<DbContextOptions<EcrDbContext>>())
                .AddInterceptors(watch.OfCommands, watch.OfTransactions)
                .Options);
        var job = new RowWindowFetchJob(
            db, [new FakeWindowSource(Result(5m))], services.GetRequiredService<ICellPatcher>(), services.GetRequiredService<IntegrationActor>(),
            clock, recalculation: null, coverage: services.GetRequiredService<ICoverageJournal>());
        await job.ExecuteAsync(
            new RowWindowFetchRequest(stand.InstanceId, 202601), Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>What a session holds: kind, mode and table.</summary>
    private async Task<IReadOnlyList<string>> LocksOfAsync(int session)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT CONCAT(l.resource_type, N' ', l.request_mode, N' ',
                   CASE WHEN l.resource_type = N'OBJECT'
                        THEN OBJECT_SCHEMA_NAME(l.resource_associated_entity_id) + N'.' + OBJECT_NAME(l.resource_associated_entity_id)
                        ELSE OBJECT_SCHEMA_NAME(p.object_id) + N'.' + OBJECT_NAME(p.object_id) END)
              FROM sys.dm_tran_locks AS l
              LEFT JOIN sys.partitions AS p ON l.resource_type IN (N'KEY', N'PAGE', N'RID', N'HOBT') AND p.hobt_id = l.resource_associated_entity_id
             WHERE l.request_session_id = @session AND l.resource_database_id = DB_ID() AND l.resource_type <> N'DATABASE';
            """;
        command.Parameters.AddWithValue("@session", session);
        var found = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found.Add(reader.GetString(0));
        }

        return found;
    }

    /// <summary>Counts the commands of the records and stops the clock when their transaction is about to end.</summary>
    private sealed class RecordWatch(Func<int, Task> whileHeld)
    {
        private readonly Stopwatch _held = new();

        public int Commands { get; private set; }

        public TimeSpan Held { get; private set; }

        public IInterceptor OfCommands => new CommandsOf(this);

        public IInterceptor OfTransactions => new TransactionsOf(this);

        private void Saw(DbCommand command)
        {
            if (command.CommandText.Contains("sp_getapplock", StringComparison.Ordinal)
                || _held.IsRunning
                || (command.CommandText.Contains("[RowWindowValue]", StringComparison.Ordinal)
                    && !command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.Ordinal)))
            {
                Commands++;
            }
        }

        private void Took(DbCommand command)
        {
            if (command.CommandText.Contains("sp_getapplock", StringComparison.Ordinal))
            {
                _held.Restart();
            }
        }

        private async Task EndsAsync(DbTransaction transaction)
        {
            if (!_held.IsRunning)
            {
                return;
            }

            Held = _held.Elapsed;
            _held.Reset();
            await whileHeld(((SqlConnection)transaction.Connection!).ServerProcessId);
        }

        private sealed class CommandsOf(RecordWatch watch) : DbCommandInterceptor
        {
            public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                watch.Saw(command);
                return ValueTask.FromResult(result);
            }

            public override ValueTask<int> NonQueryExecutedAsync(
                DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
            {
                watch.Took(command);
                return ValueTask.FromResult(result);
            }

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                watch.Saw(command);
                return ValueTask.FromResult(result);
            }
        }

        private sealed class TransactionsOf(RecordWatch watch) : DbTransactionInterceptor
        {
            public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
                DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            {
                await watch.EndsAsync(transaction);
                return result;
            }
        }
    }
}
