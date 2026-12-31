// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowRefetchLateTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F401: the hourly look for late data finds the tables the statement before found, except those whose month the load would leave alone.</summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F401")]
public sealed class RowWindowRefetchLateTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    private static readonly DateTime Now = new(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The statement before F401, word for word but for the limit.</summary>
    private static IQueryable<Found> Before(EcrDbContext db, DateTime now)
    {
        RowWindowValueStatus[] retry = [RowWindowValueStatus.NoData, RowWindowValueStatus.Partial, RowWindowValueStatus.SourceError];
        return (from v in db.RowWindowValues.AsNoTracking()
                join m in db.RowWindowMaps.AsNoTracking() on v.RowWindowMapId equals m.Id
                where v.IsCurrent && m.IsActive
                      && ((retry.Contains(v.Status) && v.ToUtc.AddDays(m.RefetchWithinDays) >= now)
                          || v.ToUtc > v.RetrievedAt)
                select new Found { TableInstanceId = v.TableInstanceId, PeriodKey = v.PeriodKey }).Distinct();
    }

    /// <summary>A table and a month.</summary>
    private sealed class Found
    {
        /// <summary>Table.</summary>
        public long TableInstanceId { get; init; }

        /// <summary>Month.</summary>
        public int PeriodKey { get; init; }
    }

    /// <param name="status">State of the record.</param>
    /// <param name="endedHoursAgo">When its window ended.</param>
    /// <param name="readHoursAgo">When it was read.</param>
    /// <param name="late">The table waits for late data.</param>
    /// <param name="active">The mapping is switched on.</param>
    /// <param name="current">It is the newest record of its cell.</param>
    /// <remarks>
    /// The mapping asks again within two days. Mutations: leave out one state; turn the comparison with the moment of the reading; leave out
    /// <c>IsActive</c>, <c>IsCurrent</c>, a state of the month or the join to the month of the own project.
    /// </remarks>
    [Theory]
    [InlineData(nameof(RowWindowValueStatus.NoData), 47, 1, true)]
    [InlineData(nameof(RowWindowValueStatus.NoData), 48, 1, true)]
    [InlineData(nameof(RowWindowValueStatus.NoData), 49, 1, false)]
    [InlineData(nameof(RowWindowValueStatus.Partial), 47, 1, true)]
    [InlineData(nameof(RowWindowValueStatus.Partial), 49, 1, false)]
    [InlineData(nameof(RowWindowValueStatus.SourceError), 47, 1, true)]
    [InlineData(nameof(RowWindowValueStatus.SourceError), 49, 50, true)]
    [InlineData(nameof(RowWindowValueStatus.Fetched), 5, 4, false)]
    [InlineData(nameof(RowWindowValueStatus.Fetched), 5, 5, false)]
    [InlineData(nameof(RowWindowValueStatus.Fetched), 5, 6, true)]
    [InlineData(nameof(RowWindowValueStatus.Fetched), 9000, 9001, true)]
    [InlineData(nameof(RowWindowValueStatus.KeptManual), 5, 6, true)]
    [InlineData(nameof(RowWindowValueStatus.KeptManual), 5, 4, false)]
    [InlineData(nameof(RowWindowValueStatus.InvalidWindow), 5, 4, false)]
    [InlineData(nameof(RowWindowValueStatus.NotApplicable), 5, 4, false)]
    [InlineData(nameof(RowWindowValueStatus.NoData), 47, 1, false, false)]
    [InlineData(nameof(RowWindowValueStatus.Fetched), 5, 6, false, true, false)]
    public async Task The_look_finds_what_the_statement_before_found(
        string status, int endedHoursAgo, int readHoursAgo, bool late, bool active = true, bool current = true)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        // The same month stays open in another project all the time.
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var month = doc.PeriodKey.Value;
        Assert.Equal(month, other.PeriodKey.Value);
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"""
            ALTER TABLE ext.RowWindowMap NOCHECK CONSTRAINT ALL;
            ALTER TABLE ext.RowWindowValue NOCHECK CONSTRAINT ALL;
            INSERT INTO ext.RowWindowMap (TableDefId, TargetColumnDefId, StartColumnDefId, EndColumnDefId, Summary, IsStep, TargetUnitId, MinPercentGood, RefetchWithinDays, IsActive)
            VALUES ({doc.TableDefId}, {doc.ColumnDefIds[0]}, 1, 2, 0, 0, 1, 0, 2, {active});
            INSERT INTO ext.RowWindowValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc,
                                            Summary, ComputedBy, TargetUnitId, PointCount, Status, RetrievedAt, IsCurrent)
            SELECT {month}, {doc.TableInstanceId}, k.RowKey, {doc.ColumnDefIds[0]}, CAST(SCOPE_IDENTITY() AS int), 1, N'tag', {Now.AddHours(-endedHoursAgo - 1)},
                   {Now.AddHours(-endedHoursAgo)}, 0, 0, 1, 1, {status}, {Now.AddHours(-readHoursAgo)}, {current}
              FROM (VALUES (N'R1'), (N'R2')) AS k (RowKey);
            """);
        await StateAsync(other.ProjectId, PeriodState.Open);

        foreach (var state in Enum.GetValues<PeriodState>())
        {
            await StateAsync(doc.ProjectId, state);
            var before = await Before(db, Now).CountAsync(f => f.TableInstanceId == doc.TableInstanceId);
            Assert.Equal(late ? 1 : 0, before);
            Assert.Equal(state is PeriodState.Open or PeriodState.Grace ? before : 0, (await QueuedAsync()).Count(r => r.TableInstanceId == doc.TableInstanceId));
        }

        Task<int> StateAsync(int project, PeriodState state)
            => db.Periods.Where(p => p.ProjectId == project && p.PeriodKeyValue == month).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, state));

        async Task<List<RowWindowFetchRequest>> QueuedAsync()
        {
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(Now);
            await new RowWindowRefetchJob(db, jobs, clock).ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            return [.. jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<RowWindowFetchRequest>()];
        }
    }
}
