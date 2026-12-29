// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueEnqueueBatchTests.cs
using System.Runtime.CompilerServices;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-calc-trigger-batch (черга в БД): пакетна постановка <see cref="DbJobQueue.EnqueueManyAsync"/> дає ТІ САМІ рядки
/// <c>itg.JobProgress</c> і ті самі результати, що <see cref="DbJobQueue.EnqueueAsync"/> по одному (нові цілі, злиття в
/// наявну Queued з об'єднанням полів натискання, витіснення Running, дубль цілі в самому пакеті, задача без цілі, відкладена,
/// злиття масиву <c>cells</c>), і звернень до SQL — стільки ж на 1, 10 і 100 постановок.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНИЙ ДОКАЗ (локально): у <c>EnqueueManyAsync</c> не передавати шлях злиття масиву (<c>m = null</c>) → рівність
/// червона (масив <c>cells</c> не зливається, наявна відчіпляється від цілі).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-calc-trigger-batch")]
public sealed class DbJobQueueEnqueueBatchTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    public async Task Пакет_дає_ті_самі_рядки_й_результати_що_поштучна_постановка()
    {
        string T(string name) => $"{Code}~batch-{name}";
        var merge = JobPayloadMerge.MergeableJobCode;
        JobEnqueueRequest[] requests =
        [
            new(Code, JobLanes.Default, """{"documentId":3}""", T("C"), 7, "corr-1", 3),
            new(Code, JobLanes.Default, """{"documentId":1,"screenPeriods":[202602]}""", T("A"), null, "corr-2", 1),
            new(Code, JobLanes.Default, """{"documentId":2}""", T("B"), 8, "corr-3", 2, SupersedeRunning: true),
            new(Code, JobLanes.Default, """{"documentId":3,"forceFull":true}""", T("C"), null, "corr-4", 3),
            new(Code, JobLanes.Default, """{"documentId":5}""", null, null, "corr-5", 5),
            new(Code, JobLanes.Default, """{"documentId":6}""", T("D"), null, "corr-6", 6, Delay: TimeSpan.FromHours(1)),
            new(merge, JobLanes.Interactive, """{"documentId":9,"cells":[1]}""", $"{merge}~batch-E", null, "corr-7", 9),
            new(merge, JobLanes.Interactive, """{"documentId":9,"cells":[2]}""", $"{merge}~batch-E", null, "corr-8", 9),
        ];

        var (oldRows, oldOutcomes) = await RunAsync(T, async queue =>
        {
            var results = new List<JobEnqueueResult>();
            foreach (var request in requests)
            {
                results.Add(await queue.EnqueueAsync(request, CancellationToken.None));
            }

            return results;
        });
        var (newRows, newOutcomes) = await RunAsync(T, queue => queue.EnqueueManyAsync(requests, CancellationToken.None));

        Assert.Equal(oldOutcomes, newOutcomes);
        Assert.Equal(oldRows, newRows);
        Assert.Contains(newRows, r => r.Contains("202601,202602", StringComparison.Ordinal));
        Assert.Contains(newRows, r => r.Contains("[1,2]", StringComparison.Ordinal));
    }

    /// <summary>A transaction of the caller locks all targets first; that costs no command of its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Пакет_шле_одне_звернення_на_кожні_500_постановок(bool ofCaller)
    {
        foreach (var n in new[] { 1, 10, 100, 1000 })
        {
            var requests = Enumerable.Range(0, n).Select(_ => Request(Target())).ToList();
            await using var host = NewHost();
            await host.Queue.EnqueueAsync(Request(Target()), CancellationToken.None); // розігрів з'єднання й моделі

            await using var tx = ofCaller ? await host.Db.Database.BeginTransactionAsync() : null;
            var tally = new CommandTally();
            var texts = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var counter = new SqlClientCommandCounter(tally, command =>
            {
                if (Measuring.Value is not { Value: true })
                {
                    return false;
                }

                texts.Enqueue(command.CommandText);
                return true;
            });
            Measuring.Value = new StrongBox<bool>(true);
            IReadOnlyList<JobEnqueueResult> results;
            try
            {
                results = await host.Queue.EnqueueManyAsync(requests, CancellationToken.None);
            }
            finally
            {
                Measuring.Value!.Value = false;
            }

            counter.AssertObserved();
            Assert.Equal(n, results.Count(r => r.Outcome == JobEnqueueOutcome.Created));
            Assert.Equal(n, results.Select(r => r.JobId).Distinct().Count());

            // Опції сесії + один пакет на 500 рядків; поштучно — по двоє на постановку.
            Assert.Equal(2 * ((n + 499) / 500), tally.Snapshot().Total);

            // One job goes without the tables of the batch: every table variable of a command costs a save about 3 ms of processor time.
            Assert.Equal(n > 1, texts.Any(t => t.Contains("@rows TABLE", StringComparison.Ordinal)));
        }
    }

    /// <summary>
    /// Однаковий стан до постановки (Queued на A з місяцем 202601, Running на B), постановка <paramref name="enqueue"/>, знімок
    /// рядків без мінливих полів (JobId, моменти) і результати як мітки рядків.
    /// </summary>
    private async Task<(List<string> Rows, List<string> Outcomes)> RunAsync(
        Func<string, string> target, Func<DbJobQueue, Task<IReadOnlyList<JobEnqueueResult>>> enqueue)
    {
        await PurgeQueueAsync();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var host = NewHost();
        labels[(await host.Queue.EnqueueAsync(
            new JobEnqueueRequest(Code, JobLanes.Default, """{"documentId":1,"screenPeriods":[202601]}""", target("A"), null, "pre-A", 1),
            CancellationToken.None)).JobId] = "pre-A";
        var running = (await host.Queue.EnqueueAsync(
            new JobEnqueueRequest(Code, JobLanes.Default, """{"documentId":2}""", target("B"), null, "pre-B", 2),
            CancellationToken.None)).JobId;
        labels[running] = "pre-B";
        await ExecAsync("UPDATE itg.JobProgress SET [State] = 'Running', Attempt = 1, ClaimToken = NEWID(), InstanceId = N'test/run', "
                        + "LeaseUntil = DATEADD(minute, 5, SYSUTCDATETIME()) WHERE JobId = @id;", running);

        var results = await enqueue(host.Queue);
        var outcomes = new List<string>();
        for (var i = 0; i < results.Count; i++)
        {
            var label = labels.TryAdd(results[i].JobId, $"r{i}") ? $"r{i}" : labels[results[i].JobId];
            outcomes.Add($"{results[i].Outcome}:{label}");
        }

        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CONCAT(JobId, N'|', JobCode, N'|', Lane, N'|', [State], N'|', Payload, N'|', TargetKey, N'|', CreatedByUserId, N'|',
                          CorrelationId, N'|', DocumentId, N'|', ReclaimCount, N'|',
                          CASE WHEN CancelRequestedAt IS NULL THEN 0 ELSE 1 END, N'|',
                          CASE WHEN AvailableAt > DATEADD(minute, 30, SYSUTCDATETIME()) THEN N'later' ELSE N'now' END)
            FROM itg.JobProgress WHERE Lane IS NOT NULL;
            """;
        var rows = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var row = reader.GetString(0);
                var id = row[..row.IndexOf('|', StringComparison.Ordinal)];
                rows.Add(labels.GetValueOrDefault(id, "?") + row[id.Length..]);
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return (rows, outcomes);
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
