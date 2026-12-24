using System.Diagnostics;
using System.Globalization;
using System.Text;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Temporary measurement: a repeated calculation of 78,000 existing cells, the store of main against this one.</summary>
[Collection("SqlServer")]
public sealed class RepeatedCalculationMeasureTests(SqlServerFixture sql)
{
    private const int Rows = 6500;
    private const int Calculated = 12;
    private const int Times = 3;
    private readonly StringBuilder _report = new();

    private static ICellStore Store(EcrDbContext db, bool main) => main ? new MainCellStore(db) : new NormalizedCellStore(db);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Repeated_calculation_and_number_of_commands()
    {
        await CommandsAsync();

        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: Calculated + 1, rowCount: Rows, ct: CancellationToken.None);
        var addresses = doc.RowIds.SelectMany(r => Enumerable.Range(1, Calculated)
            .Select(c => new CellAddress(doc.PeriodKey, r, doc.ColumnDefIds[c]))).ToArray();
        var values = Enumerable.Range(0, addresses.Length).Select(i => (decimal)i).ToArray();
        await using (var seed = builder.CreateContext())
        {
            var inputs = doc.RowIds.Select(r => new CellRecord(
                new CellAddress(doc.PeriodKey, r, doc.ColumnDefIds[0]), doc.TableDefId, new CellValueData { ValueNumeric = 1m }));
            await new NormalizedCellStore(seed).ApplyAsync(
                new CellChangeSet(doc.TableInstanceId, [.. inputs, .. addresses.Select((a, i) => Cell(doc, a, values[i]))], [], [], 1, false),
                CancellationToken.None);
            await seed.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.TableRow WITH FULLSCAN; UPDATE STATISTICS doc.CellValue WITH FULLSCAN;");
        }

        foreach (var kind in new[] { "a-same-78000-sent", "b-all-changed-78000", "c-1-percent-changed-780-sent" })
        {
            foreach (var edits in new[] { false, true })
            {
                await using (var db = builder.CreateContext())
                {
                    await db.Database.ExecuteSqlRawAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; CHECKPOINT;");
                }

                var taken = new Dictionary<bool, List<Taken>> { [true] = [], [false] = [] };
                for (var time = 0; time < Times; time++)
                {
                    foreach (var main in time % 2 == 0 ? new[] { true, false } : new[] { false, true })
                    {
                        var name = $"{kind} edits={edits} {(main ? "main" : "tip ")}";
                        try
                        {
                            var one = await OnceAsync(builder, doc, addresses, values, kind[0], time, main, edits);
                            taken[main].Add(one);
                            Say($"{name} time={time}: {one}");
                        }
                        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
                        {
                            Say($"{name} time={time}: FAILED {ex.GetType().Name} {ex.Message.Split('\n')[0]}");
                        }
                    }
                }

                foreach (var main in new[] { true, false })
                {
                    if (taken[main] is { Count: > 0 } all)
                    {
                        Say($"LEAST {kind} edits={edits} {(main ? "main" : "tip ")}: " + new Taken(
                            all.Min(t => t.CellsMs), all.Min(t => t.TotalMs), all.Min(t => t.CellsCpu), all.Min(t => t.CellsPages),
                            all.Max(t => t.LongestEdit), all.Sum(t => t.Edits), all.Sum(t => t.Lost)));
                    }
                }
            }

            await using var plans = new SqlConnection(sql.ConnectionString);
            await plans.OpenAsync();
            Say($"plans after {kind}: {await PlansAsync(plans)}");
        }

        // The short CI prints the messages of failed tests only.
        Assert.Fail(_report.ToString());
    }

    private void Say(string line) => _report.AppendLine(CultureInfo.InvariantCulture, $"MEASURE {line}");

    private static CellRecord Cell(TestDocument doc, CellAddress address, decimal value)
        => new(address, doc.TableDefId, new CellValueData { ValueNumeric = value, IsCalculated = true });

    private sealed record Taken(long CellsMs, long TotalMs, long CellsCpu, long CellsPages, long LongestEdit, int Edits, int Lost);

    /// <summary>One calculated write as the product does it: main - cells, then journal; the lane - journal, then cells.</summary>
    private static async Task<Taken> OnceAsync(
        TestDocumentBuilder builder, TestDocument doc, CellAddress[] addresses, decimal[] values, char kind, int time, bool main, bool edits)
    {
        var ct = CancellationToken.None;
        var next = (decimal[])values.Clone();
        int[] changed = kind switch
        {
            'a' => [],
            'b' => Enumerable.Range(0, next.Length).ToArray(),
            _ => Enumerable.Range(0, next.Length / 100).Select(i => (i * 100) + (time * 2) + (main ? 0 : 1)).ToArray(),
        };
        foreach (var i in changed)
        {
            next[i] += 1m;
        }

        var sent = kind == 'a' ? Enumerable.Range(0, next.Length) : changed;
        var cells = sent.Select(i => Cell(doc, addresses[i], next[i])).ToList();
        var now = DateTime.UtcNow;
        var journal = changed.Select(i => new CellChangeRecord(
            now, addresses[i], doc.DocumentId, addresses[i].TableRowId.ToString(CultureInfo.InvariantCulture), "0", "1", 1, "Recalculation",
            false, null)).ToList();

        await using var db = builder.CreateContext();
        await db.Database.OpenConnectionAsync(ct);
        var clock = Stopwatch.StartNew();
        var calculation = Task.Run(
            async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (!main && journal.Count > 0)
                {
                    await new AuditWriter(db).WriteCellChangesAsync(journal, ct);
                }

                var before = await SessionAsync(db);
                var from = clock.ElapsedMilliseconds;
                await Store(db, main).ApplyBatchAsync(
                    [new CellChangeSet(doc.TableInstanceId, cells, [], [], 1, false) { TouchesInstance = true, RowsOfNewCells = [] }], ct);
                var to = clock.ElapsedMilliseconds;
                var after = await SessionAsync(db);
                if (main && journal.Count > 0)
                {
                    await new AuditWriter(db).WriteCellChangesAsync(journal, ct);
                }

                await tx.CommitAsync(ct);
                return (Ms: to - from, Total: clock.ElapsedMilliseconds, Cpu: after.Cpu - before.Cpu, Pages: after.Pages - before.Pages);
            },
            ct);

        var waits = new List<Task<long>>();
        for (var i = 0; edits && !calculation.IsCompleted && i < 25; i++)
        {
            var row = doc.RowIds[(i * 997) % Rows];
            var number = (time * 100) + i + (main ? 0.5m : 0.25m);
            waits.Add(Task.Run(
                async () =>
                {
                    var start = clock.ElapsedMilliseconds;
                    await using var other = builder.CreateContext();
                    try
                    {
                        await Store(other, main).ApplyAsync(
                            new CellChangeSet(
                                doc.TableInstanceId,
                                [new CellRecord(new CellAddress(doc.PeriodKey, row, doc.ColumnDefIds[0]), doc.TableDefId, new CellValueData { ValueNumeric = number })],
                                [], [row], 1, false),
                            ct);
                    }
                    catch (SqlException ex) when (ex.Number == 1205)
                    {
                        return -1;
                    }

                    return clock.ElapsedMilliseconds - start;
                },
                ct));
            await Task.Delay(100, ct);
        }

        var took = await Task.WhenAll(waits);
        var done = await calculation;
        next.CopyTo(values, 0);
        return new Taken(done.Ms, done.Total, done.Cpu, done.Pages, took.DefaultIfEmpty(0).Max(), took.Length, took.Count(t => t < 0));
    }

    private static async Task<(long Cpu, long Pages)> SessionAsync(EcrDbContext db)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = "SELECT CAST(cpu_time AS bigint), logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID;";
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>The number of commands of a calculation (new cells, existing cells) and of an edit, for 1 and 10 tables.</summary>
    private async Task CommandsAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var tables in new[] { 1, 10 })
        {
            foreach (var main in new[] { true, false })
            {
                var docs = new List<TestDocument>();
                for (var i = 0; i < tables; i++)
                {
                    docs.Add(await builder.BuildAsync(columnCount: 2, rowCount: 3, ct: CancellationToken.None));
                }

                CellChangeSet Set(TestDocument d, int column, decimal value) => new(
                    d.TableInstanceId,
                    [.. d.RowIds.Select(r => new CellRecord(
                        new CellAddress(d.PeriodKey, r, d.ColumnDefIds[column]), d.TableDefId,
                        new CellValueData { ValueNumeric = value, IsCalculated = column == 1 }))],
                    [], column == 0 ? [.. d.RowIds] : [], 1, false)
                { TouchesInstance = column == 1 };

                await using var db = builder.CreateContext();
                await db.Database.OpenConnectionAsync();
                using var counter = new SqlClientCommandCounter();
                var numbers = new List<int>();
                foreach (var sets in new CellChangeSet[][]
                         {
                             [.. docs.Select(d => Set(d, 1, 1m))],
                             [.. docs.Select(d => Set(d, 1, 2m) with { RowsOfNewCells = [] })],
                             [.. docs.Select(d => Set(d, 0, 3m))],
                         })
                {
                    counter.Tally.Reset();
                    await Store(db, main).ApplyBatchAsync(sets, CancellationToken.None);
                    numbers.Add(counter.Tally.Snapshot().Total);
                }

                Say($"commands tables={tables} {(main ? "main" : "tip ")}: first calculation {numbers[0]}, repeated {numbers[1]}, edit {numbers[2]}");
            }
        }
    }

    private static async Task<string> PlansAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')
            SELECT STRING_AGG(CAST(x.t AS nvarchar(max)), ' | ')
              FROM (SELECT DISTINCT CONCAT(IIF(s.text LIKE '%LOOP JOIN, MAXDOP 1%', 'tip ', 'main '), op.n.value('(@PhysicalOp)[1]', 'nvarchar(60)'), ' ',
                                           op.n.value('(*/Object/@Index)[1]', 'nvarchar(80)')) AS t
                      FROM sys.dm_exec_cached_plans AS p
                     CROSS APPLY sys.dm_exec_sql_text(p.plan_handle) AS s
                     CROSS APPLY sys.dm_exec_query_plan(p.plan_handle) AS q
                     CROSS APPLY q.query_plan.nodes('//RelOp') AS op(n)
                     WHERE s.text LIKE '%MERGE doc.CellValue%' AND s.text NOT LIKE '%dm_exec_cached_plans%'
                       AND (op.n.value('(@PhysicalOp)[1]', 'nvarchar(60)') IN ('Hash Match', 'Merge Join', 'Parallelism')
                            OR op.n.value('(*/Object/@Table)[1]', 'nvarchar(80)') IN ('[TableRow]', '[CellValue]'))) AS x;
            """;
        return await command.ExecuteScalarAsync() as string ?? "none in the cache";
    }
}
