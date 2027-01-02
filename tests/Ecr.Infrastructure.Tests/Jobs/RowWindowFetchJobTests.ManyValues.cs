using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F436: values of thousands of rows are taken off in portions: one statement would lock the whole table for everybody else.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>More than 5000 locks of one statement become a lock of the table.</summary>
    private const int Many = 6_000;

    [Theory]
    [InlineData(1)]
    [InlineData(Many)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F436")]
    public async Task A_changed_map_takes_its_values_off_without_locking_the_table(int rows)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        var (map, source, field) = await ManyAsync(stand, rows, "Fetched", null);

        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var off = await new RowWindowMapStore(db).SupersedeFoldedValuesAsync(
            map, [new RowWindowFetchRequest(stand.InstanceId, 202601)], source, field, CancellationToken.None);

        Assert.Equal(rows, off);
        await AssertOthersWriteAsync();
        Assert.Equal(0, await db.RowWindowValues.CountAsync(v => v.TableInstanceId == stand.InstanceId && v.IsCurrent));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(Many)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F436")]
    public async Task A_returned_sheet_takes_its_refusals_off_without_locking_the_table(int rows)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await ManyAsync(stand, rows, "SourceError", "ECR-ACCS-0403");
        await using var db = sql.CreateContext();
        var sheet = await db.TableInstances.Where(i => i.PeriodKeyValue == 202601 && i.Id == stand.InstanceId)
            .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).SingleAsync();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(true);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await new MaterializationScheduler(db, jobs).EnqueueAfterSheetReturnAsync(stand.DocumentId, sheet, 202601, CancellationToken.None);

        await AssertOthersWriteAsync();
        Assert.Equal(0, await db.RowWindowValues.CountAsync(v => v.TableInstanceId == stand.InstanceId && v.IsCurrent));
    }

    /// <summary>The same answer leaves one record with the time of the last reading; another one leaves both.</summary>
    /// <param name="next">What the source answers later.</param>
    /// <param name="records">Records in the end.</param>
    [Theory]
    [InlineData(5, 1)]
    [InlineData(6, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F436")]
    public async Task A_repeated_answer_does_not_add_a_record(int next, int records)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        var first = Assert.Single(await ValuesAsync(stand));

        for (var i = 0; i < 3; i++)
        {
            await using (var db = sql.CreateContext())
            {
                // Read before the end of the window: every run asks again.
                await db.RowWindowValues.Where(v => v.TableInstanceId == stand.InstanceId && v.IsCurrent)
                    .ExecuteUpdateAsync(s => s.SetProperty(v => v.RetrievedAt, v => v.ToUtc.AddMinutes(-1)));
            }

            await RunAsync(stand, new FakeWindowSource(Result(next)));
        }

        var all = await ValuesAsync(stand);
        Assert.Equal(records, all.Count);
        var current = Assert.Single(all, v => v.IsCurrent);
        Assert.Equal((next, true), (current.ValueTarget, current.Id > first.Id && current.RetrievedAt > current.ToUtc));
        Assert.Equal(next, await NumberAsync(stand));
    }

    private async Task<(int Map, int Source, string Field)> ManyAsync(Stand stand, int rows, string status, string? error)
    {
        await using var db = sql.CreateContext();
        var map = await db.RowWindowMaps.AsNoTracking().Include(m => m.Sources).SingleAsync(m => m.TargetColumnDefId == stand.VolumeColumn);
        var source = map.Sources[0];
        await db.Database.ExecuteSqlAsync($"""
            INSERT ext.RowWindowValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc, Summary,
                ComputedBy, PointCount, TargetUnitId, Status, ErrorCode, RetrievedAt, IsCurrent)
            SELECT TOP ({rows}) 202601, {stand.InstanceId}, CONCAT(N'M', ROW_NUMBER() OVER (ORDER BY (SELECT 1))), {stand.VolumeColumn}, {map.Id},
                {source.SourceEntityId}, {source.SourceField}, '20260105', '20260106', 0, 0, 1, {stand.StdCubicId}, {status}, {error}, SYSUTCDATETIME(), 1
            FROM sys.all_columns a CROSS JOIN sys.all_columns b
            """);
        return (map.Id, source.SourceEntityId, source.SourceField);
    }

    /// <summary>Somebody else writes into the same table while the transaction of the test is open.</summary>
    /// <remarks>
    /// Asked with a second connection and not counted in <c>sys.dm_tran_locks</c>: there SQL Server 2019 shows an X lock of the object
    /// after the mere reading of the values (most likely of a statistics update), before anything is changed.
    /// </remarks>
    private async Task AssertOthersWriteAsync()
    {
        await using var other = sql.CreateContext();
        await using var transaction = await other.Database.BeginTransactionAsync();

        // A row that does not exist: the statement asks only for the lock of the table that every change of a row needs.
        await other.Database.ExecuteSqlRawAsync("""
            SET LOCK_TIMEOUT 0;
            DECLARE @n int = (SELECT COUNT(*) FROM ext.RowWindowValue WITH (UPDLOCK, ROWLOCK) WHERE PeriodKey = 202601 AND Id = -1);
            SET LOCK_TIMEOUT -1;
            """);
    }
}
