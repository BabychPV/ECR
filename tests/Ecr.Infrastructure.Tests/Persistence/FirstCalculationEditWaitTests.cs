using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A measurement: how long the edits of a large table wait for its first calculation (values and journal, one transaction).</summary>
[Collection("SqlServer")]
public sealed class FirstCalculationEditWaitTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Rows = 6500;
    private const int Calculated = 12;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task First_calculation_of_a_large_table_by_order_of_its_writes()
    {
        var report = new System.Text.StringBuilder();
        for (var round = 0; round < 6; round++)
        {
            for (var n = 0; n < 2; n++)
            {
                var mode = (round + n) % 2 == 0 ? 0 : 3;
                string line;
                try
                {
                    line = await MeasureAsync(hold: (mode & 1) == 1, journalFirst: (mode & 2) == 2, edits: round >= 3);
                }
                catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
                {
                    line = $"mode {mode.ToString(CultureInfo.InvariantCulture)}: {ex.GetType().Name} {ex.Message.Split('\n')[0]}";
                }

                report.AppendLine(CultureInfo.InvariantCulture, $"MEASURE round={round} {line}");
            }
        }

        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync();
            report.AppendLine("MEASURE plans: " + await FirstCalculationLockOrderTests.PlansOfTheCellWriteAsync(connection));
            await using var command = connection.CreateCommand();
            command.CommandText = DeadlocksSql;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"MEASURE deadlock x{reader.GetInt32(0)}: {reader.GetString(1)}");
            }
        }

        // Temporary: the short CI prints the output of failed tests only. Round 0 warms up.
        output.WriteLine(report.ToString());
        Assert.Fail(report.ToString());
    }

    private async Task<string> MeasureAsync(bool hold, bool journalFirst, bool edits)
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: Calculated + 1, rowCount: Rows, ct: ct);
        CellRecord Cell(long row, int column, decimal value) => new(
            new CellAddress(doc.PeriodKey, row, doc.ColumnDefIds[column]), doc.TableDefId,
            new CellValueData { ValueNumeric = value, IsCalculated = column > 0 });
        await using (var seed = builder.CreateContext())
        {
            await new NormalizedCellStore(seed).ApplyAsync(
                new CellChangeSet(doc.TableInstanceId, [.. doc.RowIds.Select(r => Cell(r, 0, 1m))], [], [], 1, false), ct);
            await seed.Database.ExecuteSqlRawAsync("CHECKPOINT", ct);
        }

        var cells = doc.RowIds.SelectMany(r => Enumerable.Range(1, Calculated).Select(c => Cell(r, c, r + c))).ToList();
        var now = DateTime.UtcNow;
        var journal = cells.Select(c => new CellChangeRecord(
            now, c.Address, doc.DocumentId, c.Address.TableRowId.ToString(CultureInfo.InvariantCulture), null, "1", 1, "Recalculation",
            false, null)).ToList();

        await using var db = builder.CreateContext();
        await db.Database.OpenConnectionAsync(ct);
        var before = await SessionAsync(db);
        var clock = Stopwatch.StartNew();
        var calculation = Task.Run(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (journalFirst)
            {
                await new AuditWriter(db).WriteCellChangesAsync(journal, ct);
            }

            var from = clock.ElapsedMilliseconds;
            await new NormalizedCellStore(db).ApplyBatchAsync(
                [new CellChangeSet(doc.TableInstanceId, cells, [], [], 1, false) { TouchesInstance = true, RowsOfNewCells = hold ? null : [] }], ct);
            var to = clock.ElapsedMilliseconds;
            if (!journalFirst)
            {
                await new AuditWriter(db).WriteCellChangesAsync(journal, ct);
            }

            await tx.CommitAsync(ct);
            return (from, to, total: clock.ElapsedMilliseconds);
        }, ct);

        var waits = new List<Task<long>>();
        for (var i = 0; edits && !calculation.IsCompleted && i < 25; i++)
        {
            var row = doc.RowIds[i * 997 % Rows];
            waits.Add(Task.Run(async () =>
            {
                var start = clock.ElapsedMilliseconds;
                await using var other = builder.CreateContext();
                try
                {
                    await new NormalizedCellStore(other).ApplyAsync(new CellChangeSet(doc.TableInstanceId, [Cell(row, 0, 2m)], [], [row], 1, false), ct);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex)
                {
                    return ex.Number > 0 ? -ex.Number : ex.Number;
                }

                return clock.ElapsedMilliseconds - start;
            }, ct));
            await Task.Delay(150, ct);
        }

        string failure = string.Empty;
        try
        {
            await calculation;
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or Ecr.Application.Errors.ConcurrencyConflictException)
        {
            failure = $"FAILED after {clock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)} ms: {ex.Message.Split('\n')[0]}";
        }

        var after = failure.Length > 0 ? before : await SessionAsync(db);
        var took = await Task.WhenAll(waits);
        if (failure.Length > 0)
        {
            return $"hold={hold} journalFirst={journalFirst}: {failure}";
        }

        var (cellsFrom, cellsTo, total) = await calculation;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"hold={hold} journalFirst={journalFirst}: cells {cellsTo - cellsFrom} ms, total {total} ms, locks to commit {total - cellsFrom} ms, CPU {after.Cpu - before.Cpu} ms, reads {after.Reads - before.Reads}")
            + (edits ? string.Create(CultureInfo.InvariantCulture, $", edits {took.Length} max {took.Max()} ms, failed {string.Join("/", took.Where(t => t < 0).GroupBy(t => t).Select(g => $"{-g.Key} x{g.Count()}"))}") : string.Empty)
            + "; waits so far " + after.Waits;
    }

    private static async Task<(long Cpu, long Reads, string Waits)> SessionAsync(EcrDbContext db)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            SELECT CAST(s.cpu_time AS bigint), s.logical_reads,
                   ISNULL((SELECT STRING_AGG(CONCAT(w.wait_type, ' ', w.wait_time_ms), ', ')
                             FROM (SELECT TOP (4) wait_type, wait_time_ms FROM sys.dm_exec_session_wait_stats
                                    WHERE session_id = @@SPID ORDER BY wait_time_ms DESC) AS w), '')
              FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2));
    }

    /// <summary>The deadlock reports the server keeps itself: who waited for what, equal ones counted together.</summary>
    private const string DeadlocksSql = """
        WITH g AS (
            SELECT d.n.query('.') AS x
              FROM (SELECT CAST(t.target_data AS xml) AS x
                      FROM sys.dm_xe_sessions AS s
                      JOIN sys.dm_xe_session_targets AS t ON t.event_session_address = s.address
                     WHERE s.name = 'system_health' AND t.target_name = 'ring_buffer') AS r
             CROSS APPLY r.x.nodes('RingBufferTarget/event[@name="xml_deadlock_report"]/data/value/deadlock') AS d(n)),
        line AS (
            SELECT CONCAT(
                (SELECT CONCAT(l.n.value('local-name(.)', 'nvarchar(40)'), ' ', PARSENAME(l.n.value('@objectname', 'nvarchar(200)'), 1), '.',
                               l.n.value('@indexname', 'nvarchar(80)'), ' held ', l.n.value('(owner-list/owner/@mode)[1]', 'nvarchar(20)'),
                               ' wanted ', l.n.value('(waiter-list/waiter/@mode)[1]', 'nvarchar(20)'), '; ')
                   FROM g.x.nodes('deadlock/resource-list/*') AS l(n) FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'),
                ' || ',
                (SELECT CONCAT('log ', IIF(p.n.value('@logused', 'bigint') > 100000, 'large', 'small'), ' waits ', p.n.value('@lockMode', 'nvarchar(20)'), ' in ',
                               LEFT(LTRIM(REPLACE(REPLACE(p.n.value('(executionStack/frame)[1]', 'nvarchar(max)'), CHAR(10), ' '), CHAR(13), ' ')), 60), '; ')
                   FROM g.x.nodes('deadlock/process-list/process') AS p(n) FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)')) AS t
              FROM g)
        SELECT TOP (12) COUNT(*), t FROM line GROUP BY t ORDER BY COUNT(*) DESC;
        """;
}
