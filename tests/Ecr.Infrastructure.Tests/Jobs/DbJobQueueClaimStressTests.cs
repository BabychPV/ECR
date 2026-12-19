// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueClaimStressTests.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ CALC-ENGINE-PERF (черга в БД, крок 3): 24 одночасні виконавці лейна перерахунку на справжньому SQL — claim → коротке
/// «виконання» → Complete по колу, доки черга не спорожніє. Задачі змішані, як у живому пулі: ручні кількох людей (прохід
/// «черги людей», PERF-10) і системні, частина — на спільних документах (PSS-04).
/// </summary>
/// <remarks>
/// Інваріанти: жодного взаємоблокування чи іншого збою SQL; кожна задача взята рівно раз; одночасно виконується не більше
/// стелі (<c>Jobs:Recalculation:MaxConcurrent</c>) і не більше однієї задачі на документ. Вивід — команди й час на claim.
/// <para>
/// ⛔ Власна база (<c>_claimstress</c>), видаляється: сотні рядків, вставлених і стертих у спільній базі колекції, лишали
/// статистику <c>itg.JobProgress</c>, з якою тест планів черги (<c>DbJobQueueConcurrencyTests</c>) на крихітній таблиці
/// отримував скан кластерного індексу замість пошуку (3 з 3 прогонів у парі з цим тестом).
/// </para>
/// Мутація: прибрати <c>@heavyRoom</c> з <c>HeavyCapFilter</c> — червоний (стелю перевищено).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DbJobQueueClaimStressTests(ITestOutputHelper output)
{
    private const string RecalcCode = "Ecr.Test.StressRecalcJob";

    private const int Cap = 8;

    private const int Claimers = 24;

    private const int Jobs = 240;

    [Fact]
    public async Task Двадцять_чотири_виконавці_без_взаємоблокувань_кожна_задача_раз_і_стеля_тримається()
    {
        var database = SqlServerFixture.WithOwnDatabase("_claimstress");
        await database.InitializeAsync();
        try
        {
            await StressAsync(database);
        }
        finally
        {
            await database.DisposeAsync();
            await DropAsync(database);
        }
    }

    private async Task StressAsync(SqlServerFixture database)
    {
        await using (var seed = database.CreateContext())
        {
            for (var i = 0; i < Jobs; i++)
            {
                // Кожна третя — ручна (шість людей), кожна п'ята — на одному з восьми спільних документів.
                int? user = i % 3 == 0 ? 1 + (i % 6) : null;
                long? document = i % 5 == 0 ? 9_000_000 + (i % 8) : 8_000_000 + i;
                await Queue(seed).EnqueueAsync(
                    new JobEnqueueRequest(RecalcCode, JobLanes.Recalc, "{}", CreatedByUserId: user, DocumentId: document),
                    CancellationToken.None);
            }
        }

        var claimed = new ConcurrentBag<string>();
        var failures = new ConcurrentBag<Exception>();
        var documents = new ConcurrentDictionary<long, int>();
        var inflight = 0;
        var maxInflight = 0;
        var documentOverlap = 0;
        long claimTicks = 0;
        var claimCalls = 0;
        var done = 0;
        var guard = Stopwatch.StartNew();
        using var start = new SemaphoreSlim(0);

        var workers = Enumerable.Range(0, Claimers).Select(w => Task.Run(async () =>
        {
            await using var db = database.CreateContext();
            var queue = Queue(db);
            await start.WaitAsync();

            // Стеля часу — запобіжник від зависання зламаного claim, не вимір.
            while (Volatile.Read(ref done) < Jobs && failures.IsEmpty && guard.Elapsed < TimeSpan.FromMinutes(2))
            {
                try
                {
                    var began = Stopwatch.GetTimestamp();
                    var job = await queue.ClaimAsync(
                        [JobLanes.Recalc], $"stress/{w}", JobQueueLimits.DefaultLease, CancellationToken.None);
                    Interlocked.Add(ref claimTicks, Stopwatch.GetTimestamp() - began);
                    Interlocked.Increment(ref claimCalls);
                    if (job is null)
                    {
                        await Task.Delay(2);
                        continue;
                    }

                    claimed.Add(job.Claim.JobId);
                    var now = Interlocked.Increment(ref inflight);
                    InterlockedMax(ref maxInflight, now);
                    var document = job.DocumentId ?? 0;
                    if (documents.AddOrUpdate(document, 1, (_, n) => n + 1) > 1)
                    {
                        Interlocked.Increment(ref documentOverlap);
                    }

                    await Task.Delay(3);

                    // Лічильники — ДО Complete: у базі рядок ще Running, тож у пам'яті не більше, ніж у базі.
                    documents.AddOrUpdate(document, 0, (_, n) => n - 1);
                    Interlocked.Decrement(ref inflight);
                    Assert.True(await queue.CompleteAsync(job.Claim, CancellationToken.None));
                    Interlocked.Increment(ref done);
                }
#pragma warning disable CA1031 // Будь-який збій виконавця — провал тесту з причиною, а не тихий вихід циклу.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    failures.Add(ex);
                }
            }
        })).ToArray();

        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => true);
        var wall = Stopwatch.StartNew();
        start.Release(Claimers);
        await Task.WhenAll(workers);
        wall.Stop();
        var commands = counter.Tally.Snapshot().Total;

        output.WriteLine(
            $"claimers {Claimers}, jobs {Jobs}, cap {Cap}: wall {wall.ElapsedMilliseconds} ms; claim calls {claimCalls}; " +
            $"avg claim {TimeSpan.FromTicks(claimTicks * TimeSpan.TicksPerSecond / Stopwatch.Frequency / Math.Max(1, claimCalls)).TotalMilliseconds:0.0} ms; " +
            $"max in flight {maxInflight}; SQL commands per claim call {(double)(commands - Jobs) / Math.Max(1, claimCalls):0.00} (Complete не рахується)");

        Assert.True(failures.IsEmpty, string.Join("\n", failures.Select(f => f is SqlException s ? $"SQL {s.Number}: {s.Message}" : f.ToString())));
        Assert.Equal(Jobs, claimed.Count);
        Assert.Equal(Jobs, claimed.Distinct(StringComparer.Ordinal).Count());
        Assert.InRange(maxInflight, 1, Cap);
        Assert.Equal(0, documentOverlap);

        await using var check = database.CreateContext();
        Assert.Equal(Jobs, await check.JobProgresses.CountAsync(p => p.Lane == JobLanes.Recalc && p.State == "Succeeded"));
    }

    private static DbJobQueue Queue(Ecr.Infrastructure.Persistence.EcrDbContext db)
        => new(db, new SystemClock(), new QuartzJobTypeLimiter(2, recalcMaxConcurrent: Cap));

    private static async Task DropAsync(SqlServerFixture database)
    {
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"IF DB_ID(N'{database.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{database.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database.DatabaseName}]; END";
        await command.ExecuteNonQueryAsync();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
