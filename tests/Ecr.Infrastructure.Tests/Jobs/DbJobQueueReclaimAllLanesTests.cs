// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueReclaimAllLanesTests.cs
using System.Data;
using System.Runtime.CompilerServices;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-calc-trigger-batch (AC-5, черга в БД — режим #1341): переклейм прострочених <c>Running</c> — ОДИН запит на всі лейни
/// claim, а не запит на лейн. Порядок і справедливість — ті самі, що в старого проходу по лейнах (<see cref="OldReclaimSql"/> —
/// дослівна копія з origin/main 99930f519): спершу лейн, раніший у порядку викликача (<c>JobWorker.Rotate</c>), у ньому — FIFO;
/// діти розкладу — поза <c>ClaimExceptFanOutAsync</c>, як і доти.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНИЙ ДОКАЗ (локально): у <c>DbJobQueue.ReclaimSqlFor</c> прибрати ранг лейна з <c>ORDER BY</c> → рівність червона
/// (задачі лейнів перемішуються за часом постановки); прибрати фільтр <c>FanOutParentJobId</c> → червоний випадок exceptFanOut.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-calc-trigger-batch")]
public sealed class DbJobQueueReclaimAllLanesTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    /// <summary>Порядок викликача — НЕ порядок <see cref="JobLanes.All"/>: ранг береться від викликача.</summary>
    private static readonly string[] CallerOrder = [JobLanes.Recalc, JobLanes.Default, JobLanes.Interactive];

    /// <summary>Постановка вперемішку між лейнами: FIFO без рангу лейна дав би інший порядок.</summary>
    private static readonly string[] EnqueueLanes =
    [
        JobLanes.Default, JobLanes.Recalc, JobLanes.Interactive, JobLanes.Default, JobLanes.Recalc,
        JobLanes.Interactive, JobLanes.Excel, JobLanes.Default, JobLanes.Recalc,
    ];

    /// <summary>Дитина розкладу (друга recalc-задача, <c>FanOutParentJobId</c> — з payload): переклейм без дітей її не бере.</summary>
    private const int FanOutChild = 4;

    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>Старий переклейм на ОДИН лейн — дослівно з origin/main (до AC-5).</summary>
    private const string OldReclaimSql = """
        /* ecr:jobqueue-reclaim */
        WITH candidate AS (
            SELECT TOP (1) q.*
            FROM itg.JobProgress AS q WITH (ROWLOCK, READPAST, UPDLOCK)
            WHERE q.Lane = @lane AND q.Lane IS NOT NULL
              AND q.[State] = 'Running' AND q.LeaseUntil < CAST(SYSUTCDATETIME() AS datetime2(3))
              AND q.CancelRequestedAt IS NULL
              AND ISNULL(q.ReclaimCount, 0) < @maxReclaims
            ORDER BY q.AvailableAt, q.EnqueueSeq, q.JobId)
        UPDATE candidate SET
            ClaimToken = @token, InstanceId = @owner,
            LeaseUntil = DATEADD(millisecond, @leaseMs, SYSUTCDATETIME()),
            HeartbeatAt = @shown, UpdatedAt = @shown
            , ReclaimCount = ISNULL(ReclaimCount, 0) + 1
        OUTPUT inserted.JobId;
        """;

    private static readonly string OldReclaimExceptFanOutSql = OldReclaimSql.Replace(
        "ORDER BY q.AvailableAt, q.EnqueueSeq, q.JobId)", "AND q.FanOutParentJobId IS NULL\n    ORDER BY q.AvailableAt, q.EnqueueSeq, q.JobId)", StringComparison.Ordinal);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Один_запит_переклейму_дає_той_самий_порядок_що_прохід_по_лейнах(bool exceptFanOut)
    {
        var lanes = CallerOrder.Append(JobLanes.Excel).ToArray();

        // Новий шлях: claim черги, поки переклеймлює.
        var labels = await ArrangeExpiredAsync();
        var actual = new List<string>();
        await using (var host = NewHost())
        {
            while (await (exceptFanOut
                       ? host.Queue.ClaimExceptFanOutAsync(lanes, "test/new", JobQueueLimits.DefaultLease, CancellationToken.None)
                       : host.Queue.ClaimAsync(lanes, "test/new", JobQueueLimits.DefaultLease, CancellationToken.None)) is { } job)
            {
                Assert.True(job.Reclaimed);
                actual.Add(labels[job.Claim.JobId]);
            }
        }

        // Старий шлях на тих самих даних: лейн за лейном, перший знайдений.
        labels = await ArrangeExpiredAsync();
        var expected = new List<string>();
        while (await OldClaimAsync(lanes, exceptFanOut) is { } jobId)
        {
            expected.Add(labels[jobId]);
        }

        Assert.Equal(expected, actual);
        Assert.Equal(exceptFanOut ? EnqueueLanes.Length - 1 : EnqueueLanes.Length, actual.Count);
        Assert.StartsWith(JobLanes.Recalc, actual[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claim_на_чотири_лейни_шле_один_запит_переклейму()
    {
        await using var host = NewHost();
        var lanes = CallerOrder.Append(JobLanes.Excel).ToArray();
        Assert.Null(await host.Queue.ClaimAsync(lanes, "test/warm", JobQueueLimits.DefaultLease, CancellationToken.None));

        var tally = new CommandTally();
        using var counter = new SqlClientCommandCounter(
            tally, c => Measuring.Value is { Value: true } && c.CommandText.Contains("ecr:jobqueue-reclaim", StringComparison.Ordinal));
        Measuring.Value = new StrongBox<bool>(true);
        try
        {
            Assert.Null(await host.Queue.ClaimAsync(lanes, "test/count", JobQueueLimits.DefaultLease, CancellationToken.None));
        }
        finally
        {
            Measuring.Value!.Value = false;
        }

        // До AC-5 — чотири (по запиту на лейн).
        Assert.Equal(1, tally.Snapshot().Total);
    }

    /// <summary>
    /// Задачі <see cref="EnqueueLanes"/> по черзі, усі взяті в роботу й з простроченою орендою; одна дитина розкладу
    /// (<see cref="FanOutChild"/>). Повертає мітки «лейн#номер постановки» за JobId.
    /// </summary>
    private async Task<Dictionary<string, string>> ArrangeExpiredAsync()
    {
        await PurgeQueueAsync();
        var labels = new Dictionary<string, string>();
        await using var host = NewHost();
        for (var i = 0; i < EnqueueLanes.Length; i++)
        {
            var jobId = (await host.Queue.EnqueueAsync(
                new JobEnqueueRequest(Code, EnqueueLanes[i], i == FanOutChild ? """{"fanOutParentJobId":"parent-of-test"}""" : "{}", Target()),
                CancellationToken.None)).JobId;
            labels[jobId] = $"{EnqueueLanes[i]}#{i}";
            await Task.Delay(5);
        }

        foreach (var jobId in labels.Keys)
        {
            await ExecAsync(
                "UPDATE itg.JobProgress SET [State] = 'Running', Attempt = 1, ClaimToken = NEWID(), InstanceId = N'test/dead', "
                + "LeaseUntil = DATEADD(second, -5, SYSUTCDATETIME()) WHERE JobId = @id;",
                jobId);
        }

        return labels;
    }

    private async Task<string?> OldClaimAsync(string[] lanes, bool exceptFanOut)
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var lane in lanes)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;\n" + (exceptFanOut ? OldReclaimExceptFanOutSql : OldReclaimSql);
            command.Parameters.Add("@lane", SqlDbType.VarChar, JobLanes.MaxLength).Value = lane;
            command.Parameters.Add("@token", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
            command.Parameters.Add("@owner", SqlDbType.NVarChar, 200).Value = "test/old";
            command.Parameters.Add("@leaseMs", SqlDbType.Int).Value = (int)JobQueueLimits.DefaultLease.TotalMilliseconds;
            command.Parameters.Add("@maxReclaims", SqlDbType.Int).Value = JobQueueLimits.MaxReclaims;
            command.Parameters.Add("@shown", SqlDbType.DateTime2).Value = DateTime.UtcNow;
            if (await command.ExecuteScalarAsync() is string jobId)
            {
                return jobId;
            }
        }

        return null;
    }

    private async Task PurgeQueueAsync()
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM itg.JobProgress WHERE Lane IS NOT NULL;";
        await command.ExecuteNonQueryAsync();
    }
}
