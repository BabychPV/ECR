using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal: the nightly check names every stored recalculation that cannot be read, and only these. The finding goes away
/// when the record is no longer pending.
/// </summary>
/// <remarks>Mutation: do not collect <c>UnreadableRecalculationsAsync</c> - red.</remarks>
[Collection("SqlServer")]
public sealed class UnreadableRecalculationCheckTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Nightly_check_names_a_stored_recalculation_that_cannot_be_read_until_it_is_settled()
    {
        var key = Guid.NewGuid().ToString("N");
        long[] broken = [await StoreAsync(RecalcIntents.DocumentPeriods, "a" + key, "not json"), await StoreAsync(RecalcIntents.DocumentPeriods, "b" + key, "{}"),
            await StoreAsync(RecalcIntents.SourceApproval, "c" + key, "not json")];
        long[] readable = [await StoreAsync(RecalcIntents.DocumentPeriods, "d" + key, """{"projectId":1,"documents":[]}"""),

            // Another kind names no documents: that is how it is written, not a fault.
            await StoreAsync(RecalcIntents.SourceApproval, "e" + key, """{"documentId":1}""")];
        long[] all = [.. broken, .. readable];
        try
        {
            await RunJobAsync(day: 18);
            var found = await FindingsAsync(all);
            Assert.Equal(broken, found.Select(f => f.Id));
            Assert.True(JobProgressMessageCodec.TryDecode(found[0].Message, out var envelope), found[0].Message);
            Assert.Equal("consistency.finding.RECALCULATION_UNREADABLE", envelope.Key);
            Assert.Equal(
                (broken[0].ToString(CultureInfo.InvariantCulture), "a" + key), (envelope.Params!["intentId"], envelope.Params["key"]));

            await SettleAsync(key);
            // The next night: only a finding older than the run can go away.
            await RunJobAsync(day: 19);
            Assert.Empty(await FindingsAsync(all));
        }
        finally
        {
            await SettleAsync(key);
        }
    }

    /// <summary>Due far in the future, so no dispatcher takes it.</summary>
    private async Task<long> StoreAsync(string kind, string key, string payload)
    {
        await using var db = sql.CreateContext();
        return (await db.Database.SqlQuery<long>($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
            OUTPUT INSERTED.Id AS Value
            VALUES ({kind}, {key}, {payload}, SYSUTCDATETIME(), '2099-01-01', 1)
            """).ToListAsync()).Single();
    }

    private async Task SettleAsync(string key)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE itg.RecalcOutbox SET DispatchedAt = SYSUTCDATETIME() WHERE DedupKey LIKE {"_" + key} AND DispatchedAt IS NULL");
    }

    private async Task RunJobAsync(int day)
    {
        await using var db = sql.CreateContext();
        var job = new ConsistencyCheckJob(
            db, Substitute.For<IOrphanScanner>(), new TestClock(new DateTime(2026, 11, day, 3, 0, 0, DateTimeKind.Utc)),
            Substitute.For<IConsistencyMetrics>(), dependencyGraph: DependencyGraphTestKit.Provider(db));
        await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    private async Task<List<Finding>> FindingsAsync(long[] ids)
    {
        await using var db = sql.CreateContext();
        var found = await db.Database.SqlQuery<Finding>(
            $"SELECT EntityId AS Id, Message FROM aud.ConsistencyIssue WHERE RuleCode = {ConsistencyCheckJob.RecalculationUnreadableRule}").ToListAsync();
        return [.. found.Where(f => ids.Contains(f.Id)).OrderBy(f => f.Id)];
    }

    private sealed record Finding(long Id, string Message);
}
