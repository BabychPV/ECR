// tests/Ecr.Infrastructure.Tests/Persistence/ViewClaimPeriodTests.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A change set with row versions but no cells (every edited cell belongs to another month) claims and touches its rows in
/// the period it names, in the common lock order, and still refuses a stale version.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ViewClaimPeriodTests(SqlServerFixture sql)
{
    /// <summary>The view is the later month: before, a claim without a period went last whatever its month was.</summary>
    [Fact]
    public async Task Claims_and_touches_go_by_period_then_row()
    {
        var fx = await ArrangeAsync();
        var versions = await fx.VersionsAsync(fx.Late);
        var claimed = fx.Late.RowIds.Skip(1).Reverse().ToDictionary(id => id, id => versions[id]);

        // The first row of the view has no version (a row created by this very edit): it is touched, not claimed.
        var view = new CellChangeSet(
            fx.Late.TableInstanceId, [], [], [.. fx.Late.RowIds.Reverse()], 1, false, claimed, fx.Late.PeriodKey);
        var last = fx.Owner(fx.Last, 5m);
        var early = fx.Owner(fx.Early, 5m);

        var trace = new List<string>();
        LockOrder.Sink = trace;
        try
        {
            await using var db = fx.Builder.CreateContext();
            await new NormalizedCellStore(db).ApplyBatchAsync([view, last, early], CancellationToken.None);
        }
        finally
        {
            LockOrder.Sink = null;
        }

        Assert.Equal(
            [
                $"claim p={fx.Late.PeriodKey.Value} ids={string.Join(',', claimed.Keys.Order())}",
                $"touch p={fx.Early.PeriodKey.Value} ids={fx.Early.RowIds[0]}",
                $"touch p={fx.Late.PeriodKey.Value} ids={fx.Late.RowIds[0]}",
                $"touch p={fx.Last.PeriodKey.Value} ids={fx.Last.RowIds[0]}",
            ],
            trace.Where(t => t.StartsWith("claim", StringComparison.Ordinal) || t.StartsWith("touch", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_stale_version_is_refused_and_the_cell_of_the_other_month_is_not_written()
    {
        var fx = await ArrangeAsync();
        var row = fx.Late.RowIds[0];
        var version = (await fx.VersionsAsync(fx.Late))[row];

        await fx.ApplyAsync(row, version, 1m);
        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => fx.ApplyAsync(row, version, 2m));

        Assert.Equal(ErrorCodes.CellConflict, conflict.ErrorCode);
        Assert.Equal([row], Assert.IsAssignableFrom<IReadOnlyList<long>>(conflict.Details![CellChangeSet.StaleRowIdsDetail]));
        Assert.Equal(1m, await fx.StoredAsync());
    }

    /// <summary>The store itself decides the race: both writers hold the same version and nothing checks it before.</summary>
    [Fact]
    public async Task Of_two_writers_at_the_same_moment_exactly_one_wins()
    {
        var fx = await ArrangeAsync();
        var row = fx.Late.RowIds[0];

        for (var round = 1; round <= 20; round++)
        {
            var version = (await fx.VersionsAsync(fx.Late))[row];
            using var start = new SemaphoreSlim(0);
            var values = new[] { (round * 10m) + 1, (round * 10m) + 2 };
            var writers = values.Select(value => Task.Run(async () =>
            {
                await start.WaitAsync();
                try
                {
                    await fx.ApplyAsync(row, version, value);
                    return true;
                }
                catch (ConcurrencyConflictException)
                {
                    return false;
                }
            })).ToArray();
            start.Release(2);
            var won = await Task.WhenAll(writers);

            Assert.True(won[0] ^ won[1], $"round {round}: {won[0]}, {won[1]}");
            Assert.Equal(won[0] ? values[0] : values[1], await fx.StoredAsync());
        }
    }

    /// <summary>
    /// The cell changed after it was read, but to the very value being written: nothing is lost, so it is no conflict, and the
    /// store says so - the journal must not claim a change that did not happen.
    /// </summary>
    [Theory]
    [InlineData(7, true)]
    [InlineData(8, false)]
    public async Task A_cell_changed_to_the_value_being_written_is_no_conflict(int written, bool accepted)
    {
        var fx = await ArrangeAsync();
        await using var db = fx.Builder.CreateContext();
        var store = new NormalizedCellStore(db);
        await store.ApplyBatchAsync([fx.Owner(fx.Early, 7m)], CancellationToken.None);

        var address = new CellAddress(fx.Early.PeriodKey, fx.Early.RowIds[0], fx.Doc.ColumnDefIds[1]);
        var held = new HashSet<CellAddress>();
        var late = fx.Owner(fx.Early, written) with
        {
            ExpectedCells = new Dictionary<CellAddress, CellValueData?> { [address] = new() { ValueNumeric = 1m } },
            AlreadyHeld = held,
        };

        if (accepted)
        {
            await store.ApplyBatchAsync([late], CancellationToken.None);
            Assert.Equal([address], held);
        }
        else
        {
            var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => store.ApplyBatchAsync([late], CancellationToken.None));
            Assert.True(conflict.Details!.ContainsKey(CellChangeSet.StaleCellsDetail));
            Assert.Empty(held);
        }

        Assert.Equal(7m, await fx.StoredAsync());
    }

    /// <summary>A set that names one period and carries cells of another would look for its rows in the wrong partition.</summary>
    [Fact]
    public async Task A_set_whose_cells_are_in_another_period_is_refused()
    {
        var fx = await ArrangeAsync();
        await using var db = fx.Builder.CreateContext();
        var wrong = fx.Owner(fx.Early, 9m) with { PeriodKey = fx.Late.PeriodKey };

        await Assert.ThrowsAsync<ArgumentException>(
            () => new NormalizedCellStore(db).ApplyBatchAsync([wrong], CancellationToken.None));
        Assert.Null(await fx.StoredAsync());
    }

    private async Task<Fixture> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 3);
        var early = new TestPeriodInstance(doc.PeriodKey, doc.TableInstanceId, doc.RowIds, []);
        var late = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202602));
        var last = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        return new Fixture(builder, doc, early, late, last);
    }

    private sealed record Fixture(
        TestDocumentBuilder Builder, TestDocument Doc, TestPeriodInstance Early, TestPeriodInstance Late, TestPeriodInstance Last)
    {
        /// <summary>The set of an owner month: one cell of its first row, no expected versions.</summary>
        public CellChangeSet Owner(TestPeriodInstance owner, decimal value)
            => new(
                owner.TableInstanceId,
                [
                    new CellRecord(
                        new CellAddress(owner.PeriodKey, owner.RowIds[0], Doc.ColumnDefIds[1]), Doc.TableDefId,
                        new CellValueData { ValueNumeric = value }),
                ],
                [], [owner.RowIds[0]], 1, false);

        /// <summary>An edit made in the later month of a cell that the early month owns.</summary>
        public async Task ApplyAsync(long viewRowId, string version, decimal value)
        {
            await using var db = Builder.CreateContext();
            var view = new CellChangeSet(
                Late.TableInstanceId, [], [], [viewRowId], 1, false,
                new Dictionary<long, string> { [viewRowId] = version }, Late.PeriodKey);
            await new NormalizedCellStore(db).ApplyBatchAsync([view, Owner(Early, value)], CancellationToken.None);
        }

        public async Task<decimal?> StoredAsync()
        {
            await using var db = Builder.CreateContext();
            return await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == Early.PeriodKey.Value && c.TableRowId == Early.RowIds[0] && c.ColumnDefId == Doc.ColumnDefIds[1])
                .Select(c => c.ValueNumeric).SingleOrDefaultAsync();
        }

        public async Task<Dictionary<long, string>> VersionsAsync(TestPeriodInstance instance)
        {
            await using var db = Builder.CreateContext();
            return await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == instance.PeriodKey.Value && r.TableInstanceId == instance.TableInstanceId)
                .ToDictionaryAsync(r => r.Id, r => Convert.ToBase64String(r.RowVersion));
        }
    }
}
