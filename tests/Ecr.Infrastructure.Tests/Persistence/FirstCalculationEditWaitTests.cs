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

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Edits_during_the_first_calculation_of_a_large_table(bool inputsExist, bool rowsHeldFirst)
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: Calculated + 1, rowCount: Rows, ct: ct);
        CellRecord Cell(long row, int column, decimal value) => new(
            new CellAddress(doc.PeriodKey, row, doc.ColumnDefIds[column]), doc.TableDefId,
            new CellValueData { ValueNumeric = value, IsCalculated = column > 0 });
        if (inputsExist)
        {
            await using var seed = builder.CreateContext();
            await new NormalizedCellStore(seed).ApplyAsync(
                new CellChangeSet(doc.TableInstanceId, [.. doc.RowIds.Select(r => Cell(r, 0, 1m))], [], [], 1, false), ct);
        }

        var cells = doc.RowIds.SelectMany(r => Enumerable.Range(1, Calculated).Select(c => Cell(r, c, r + c))).ToList();
        var now = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        var calculation = Task.Run(async () =>
        {
            await using var db = builder.CreateContext();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await new NormalizedCellStore(db).ApplyBatchAsync(
                [new CellChangeSet(doc.TableInstanceId, cells, [], [], 1, false) 
                {
                    TouchesInstance = true,
                    RowsOfNewCells = rowsHeldFirst ? null : [], // empty: as before the repair, no row is held in advance
                }], ct);
            var written = clock.ElapsedMilliseconds;
            await new AuditWriter(db).WriteCellChangesAsync(
                [.. cells.Select(c => new CellChangeRecord(
                    now, c.Address, doc.DocumentId, c.Address.TableRowId.ToString(CultureInfo.InvariantCulture), null, "1", 1, "Recalculation",
                    false, null))], ct);
            await tx.CommitAsync(ct);
            return (written, total: clock.ElapsedMilliseconds);
        }, ct);

        await Task.Delay(300, ct);
        var edits = new List<Task<(long Start, long Took, string Result)>>();
        for (var i = 0; !calculation.IsCompleted && i < 60; i++)
        {
            var row = doc.RowIds[i * 997 % Rows];
            edits.Add(Task.Run(async () =>
            {
                var start = clock.ElapsedMilliseconds;
                var result = "ok";
                try
                {
                    await using var db = builder.CreateContext();
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    await new NormalizedCellStore(db).ApplyAsync(new CellChangeSet(doc.TableInstanceId, [Cell(row, 0, 2m)], [], [row], 1, false), ct);
                    await tx.CommitAsync(ct);
                }
                catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or Ecr.Application.Errors.ConcurrencyConflictException)
                {
                    result = ex is Microsoft.Data.SqlClient.SqlException s ? $"SQL {s.Number.ToString(CultureInfo.InvariantCulture)}" : "409";
                }

                return (start, clock.ElapsedMilliseconds - start, result);
            }, ct));
            await Task.Delay(150, ct);
        }

        var done = await calculation;
        var seen = await Task.WhenAll(edits);
        var took = seen.Select(e => e.Took).Order().ToArray();
        var report =
            $"MEASURE inputsExist={inputsExist} rowsHeldFirst={rowsHeldFirst} cells={cells.Count} cells written at {done.written} ms, commit at {done.total} ms; "
            + $"edits {took.Length}: median {took[took.Length / 2]} ms, max {took[^1]} ms; "
            + string.Join(", ", seen.GroupBy(e => e.Result).Select(g => $"{g.Key} x{g.Count()}"))
            + "\n" + string.Join(" ", seen.Select(e => $"{e.Start}+{e.Took}"));
        output.WriteLine(report);

        // Temporary: the short CI prints the output of failed tests only.
        Assert.Fail(report);
    }
}
