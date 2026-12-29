// tests/Ecr.Infrastructure.Tests/Jobs/SupersededResultsSweepJobTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Окрема тимчасова база для нічної задачі: прохід глобальний і не повинен чіпати спільну базу колекції.</summary>
public sealed class SweepDatabase : IAsyncLifetime
{
    private readonly SqlServerFixture database = SqlServerFixture.WithOwnDatabase("_supsweep");

    /// <summary>Рядок підключення до окремої бази.</summary>
    public string ConnectionString => database.ConnectionString;

    /// <inheritdoc />
    public async Task InitializeAsync() => await database.InitializeAsync();

    /// <inheritdoc />
    public async Task DisposeAsync() => await database.DisposeAsync();
}

/// <summary>
/// Q-17 / <c>D-560</c>: нічна задача <see cref="SupersededResultsSweepJob"/> - разове прибирання й страховка швидкого
/// шляху (рішення людини 20.11: для «документ × період» лишається лише останній ланцюг; прибраний прогін зникає
/// повністю, разом із рядком <c>calc.CalculationRun</c>; актуальний результат є завжди).
/// </summary>
/// <remarks>
/// Мутаційні докази: додати <c>Current</c> до <c>SupersededResultsPurger.EligibleSql</c> - тести «Current/Running
/// цілі» і гонитви з перерахунком червоніють; прибрати умову «новіший Current у ланцюгу» для <c>Failed</c> - тест
/// «Failed новіший за актуальний лишається» червоніє; прибрати перевірку невідомих статусів - тест aborted червоніє;
/// прибрати <c>DeleteEnabled</c> - dry-run видаляє; прибрати зупинку на журналі - тест logFull червоніє.
/// </remarks>
public sealed class SupersededResultsSweepJobTests(SweepDatabase database) : IClassFixture<SweepDatabase>
{
    private static readonly DateTime T0 = new(2026, 10, 28, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>Годинник проходу: понад <see cref="SupersededPurgeOptions.FailedRunGrace"/> після прогонів стенду.</summary>
    private static readonly DateTime SweepNow = T0.AddDays(3);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Dry_run_лічить_кандидатів_за_таблицями_і_прогонами_і_нічого_не_видаляє()
    {
        var data = await ArrangeAsync(202601);

        var outcome = await RunAsync(PurgeKit.On() with { DeleteEnabled = false });

        // Кандидати: Superseded (3/2/2) і Failed, старіший за актуальний (1/1/1); Failed новіший - ні.
        Assert.Equal(SupersededSweepOutcome.DryRunMode, outcome.Mode);
        Assert.Equal(4, outcome.Candidates[SupersededResultsPurger.ResultTable]);
        Assert.Equal(3, outcome.Candidates[SupersededResultsPurger.StepTable]);
        Assert.Equal(3, outcome.Candidates[SupersededResultsPurger.InputTable]);
        Assert.Equal(2, outcome.Candidates[SupersededResultsPurger.RunTable]);
        Assert.Equal(2, outcome.RunCandidates);
        Assert.True(outcome.RunIndexes);
        Assert.True(outcome.StatusHistogram["Superseded"] >= 1);

        await using var db = data.Stand.Builder.CreateContext();
        Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(db, data.Superseded));
        Assert.Equal((1, 1, 1), await PurgeKit.CountsAsync(db, data.FailedOld));
        Assert.True(await PurgeKit.RunExistsAsync(db, data.Superseded));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Видалення_відновлюється_між_проходами_лишає_Current_Running_і_останню_спробу_і_ідемпотентне()
    {
        var data = await ArrangeAsync(202602);
        var options = PurgeKit.On(batch: 2) with { MaxBatchesPerRun = 2 };

        var first = await RunAsync(options);
        Assert.Equal(SupersededSweepOutcome.DeleteMode, first.Mode);
        Assert.False(first.Complete, "стеля пакетів мала зупинити прохід раніше");
        Assert.Equal(2, first.Batches);
        Assert.Equal("maxBatches", first.StopReason);

        // Наступні проходи доїдають решту; прогрес - у самих даних.
        var rounds = 0;
        SupersededSweepOutcome last;
        do
        {
            last = await RunAsync(options);
            rounds++;
        }
        while (!last.Complete && rounds < 30);

        Assert.True(last.Complete);

        await using var db = data.Stand.Builder.CreateContext();
        Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(db, data.Superseded));
        Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(db, data.FailedOld));
        Assert.False(await PurgeKit.RunExistsAsync(db, data.Superseded));
        Assert.False(await PurgeKit.RunExistsAsync(db, data.FailedOld));

        // Ланцюг документа: актуальний, остання (невдала) спроба після нього і той, що ще рахується, - цілі.
        Assert.Equal((2, 1, 1), await PurgeKit.CountsAsync(db, data.Current));
        Assert.Equal((1, 1, 1), await PurgeKit.CountsAsync(db, data.FailedNew));
        Assert.Equal((2, 1, 1), await PurgeKit.CountsAsync(db, data.Running));
        Assert.Equal(
            [data.Current, data.FailedNew, data.Running],
            await db.CalculationRuns.AsNoTracking()
                .Where(r => r.ProjectId == data.Stand.Document.ProjectId)
                .OrderBy(r => r.Id)
                .Select(r => r.Id)
                .ToListAsync());

        var again = await RunAsync(options);
        Assert.True(again.Complete);
        Assert.Empty(again.Deleted);
        Assert.Equal(0, again.RunCandidates);
    }

    /// <remarks>
    /// ⛔ <c>Failed</c> може бути «живим»: <c>AbandonedWorkSweeper</c> закриває <c>Running</c> старший за 2 год, а прогін,
    /// завершившись, ще зробить себе актуальним. Тому <c>Failed</c> прибирається лише через
    /// <see cref="SupersededPurgeOptions.FailedRunGrace"/> від старту. Мутація: прибрати <c>StartedAt &lt; @failedBefore</c>
    /// з <c>EligibleSql</c> - тест червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Failed_молодший_за_добу_не_прибирається_навіть_старіший_за_актуальний()
    {
        var data = await ArrangeAsync(202610);

        var young = await RunAsync(PurgeKit.On(), now: T0.AddHours(6));
        Assert.True(young.Complete);

        await using var db = data.Stand.Builder.CreateContext();
        Assert.Equal((1, 1, 1), await PurgeKit.CountsAsync(db, data.FailedOld));
        Assert.True(await PurgeKit.RunExistsAsync(db, data.FailedOld));

        // Superseded - кінцевий стан, не чекає.
        Assert.False(await PurgeKit.RunExistsAsync(db, data.Superseded));

        await RunAsync(PurgeKit.On());
        Assert.False(await PurgeKit.RunExistsAsync(db, data.FailedOld));
    }

    /// <summary>
    /// ✎ D-560, конкурентність: перерахунки того самого документа й періоду (новий <c>Running</c> пише рядки → перемикання
    /// актуальності → швидкий шлях прибирання) ідуть паралельно з нічним проходом, а читач актуального результату весь
    /// цей час читає. Читач ЖОДНОГО разу не отримує порожньо чи неповно; наприкінці лишається рівно один актуальний
    /// прогін із повним набором рядків, і жодного прогону, що підлягає прибиранню.
    /// </summary>
    /// <remarks>
    /// Мутація: додати <c>Current</c> до <c>EligibleSql</c> - читач бачить порожньо, актуальний без рядків.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прибирання_паралельно_з_перерахунками_ніколи_не_лишає_період_без_актуального_результату()
    {
        var data = await ArrangeAsync(202611);
        var stand = data.Stand;
        const int Recalculations = 20;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        // Історія на старт: десять замінених прогонів документа з рядками - нічному проходу є що їсти.
        for (var i = 0; i < 10; i++)
        {
            await AddRunWithRowsAsync(stand, "Superseded", T0.AddMinutes(-100 + i), 40, 40, 40);
        }

        var recalculating = true;
        var problems = new System.Collections.Concurrent.ConcurrentQueue<string>();

        async Task RecalculateAsync()
        {
            try
            {
                for (var i = 1; i <= Recalculations; i++)
                {
                    long next;
                    await using (var db = stand.Builder.CreateContext())
                    {
                        next = await PurgeKit.AddRunAsync(db, stand, "Running", T0.AddMinutes(i));
                        await PurgeKit.InsertRowsAsync(db, stand, next, 2, 1, 1, "N" + i);
                    }

                    await CompleteAsync(stand, next, cts.Token);
                }
            }
            finally
            {
                Volatile.Write(ref recalculating, false);
            }
        }

        async Task SweepAsync()
        {
            while (Volatile.Read(ref recalculating))
            {
                await RunAsync(PurgeKit.On(batch: 7));
            }

            await RunAsync(PurgeKit.On(batch: 7));
        }

        async Task ReadAsync()
        {
            var reads = 0;
            while (Volatile.Read(ref recalculating) || reads == 0)
            {
                await using var db = stand.Builder.CreateContext();
                var rows = await new CalculationResultStore(db, new TestClock(SweepNow))
                    .ReadCurrentAsync(stand.Document.DocumentId, stand.Period, cts.Token);
                if (rows.Count != 2)
                {
                    problems.Enqueue($"читання {reads}: {rows.Count} рядків замість 2");
                }

                reads++;
            }
        }

        await Task.WhenAll(RecalculateAsync(), SweepAsync(), ReadAsync());

        Assert.Empty(problems);

        await using var check = stand.Builder.CreateContext();
        var current = await check.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == stand.Document.DocumentId && r.Status == "Current")
            .Select(r => r.Id)
            .ToListAsync();
        var only = Assert.Single(current);
        Assert.Equal((2, 1, 1), await PurgeKit.CountsAsync(check, only));
        var rows = await new CalculationResultStore(check, new TestClock(SweepNow))
            .ReadCurrentAsync(stand.Document.DocumentId, stand.Period, CancellationToken.None);
        Assert.All(rows, r => Assert.Equal("N" + Recalculations, r.OutputCode));

        // Замінених прогонів документа не лишилось - ні рядків, ні самих прогонів.
        Assert.Equal(
            0,
            await check.CalculationRuns.AsNoTracking()
                .CountAsync(r => r.DocumentId == stand.Document.DocumentId && r.Status == "Superseded"));
        Assert.Equal(0, await PurgeKit.NonCurrentRowsAsync(check, stand) - await FailedNewRowsAsync(check, data));
    }

    /// <summary>Рядки останньої (невдалої) спроби стенду - вона законно лишається поза «Current/Running».</summary>
    private static async Task<int> FailedNewRowsAsync(EcrDbContext db, SweepData data)
    {
        var (results, steps, inputs) = await PurgeKit.CountsAsync(db, data.FailedNew);
        return results + steps + inputs;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_індексів_прогону_запасна_форма_прибирає_лише_рядки()
    {
        var data = await ArrangeAsync(202612);
        await ExecuteAsync("""
            DROP INDEX IX_CalculationStep_Run ON calc.CalculationStep;
            """);
        try
        {
            var outcome = await RunAsync(PurgeKit.On(batch: 2));

            Assert.False(outcome.RunIndexes);
            Assert.True(outcome.Complete);

            await using var db = data.Stand.Builder.CreateContext();
            Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(db, data.Superseded));
            Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(db, data.FailedOld));
            Assert.Equal((2, 1, 1), await PurgeKit.CountsAsync(db, data.Current));
            Assert.Equal((1, 1, 1), await PurgeKit.CountsAsync(db, data.FailedNew));

            // Рядки прогонів лишаються: без індексу перевірка FK сканувала б усю таблицю.
            Assert.True(await PurgeKit.RunExistsAsync(db, data.Superseded));
        }
        finally
        {
            await ExecuteAsync("""
                CREATE NONCLUSTERED INDEX IX_CalculationStep_Run ON calc.CalculationStep (CalculationRunId)
                    WITH (DATA_COMPRESSION = PAGE) ON ps_ByPeriodKey (PeriodKey);
                """);
        }

        // З індексом наступний прохід доїдає й рядки прогонів.
        await RunAsync(PurgeKit.On());
        await using var after = data.Stand.Builder.CreateContext();
        Assert.False(await PurgeKit.RunExistsAsync(after, data.Superseded));
    }

    /// <summary>
    /// A submission that isn't committed yet keeps its run whole, and the other runs go. In both forms of the pass: a database upgraded
    /// without its script has no indexes of the runs, and the pass goes by months.
    /// </summary>
    [Theory]
    [InlineData(202705, false)]
    [InlineData(202707, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_submission_going_on_keeps_its_run_whole_and_the_other_runs_go(int period, bool byRun)
    {
        var data = await ArrangeAsync(period);
        var document = data.Stand.Document;
        await using var db = data.Stand.Builder.CreateContext();
        if (!byRun)
        {
            await ExecuteAsync("DROP INDEX IX_CalculationStep_Run ON calc.CalculationStep;");
        }

        try
        {
            await using (var submission = data.Stand.Builder.CreateContext())
            {
                await using var transaction = await submission.Database.BeginTransactionAsync();
                var resource = SheetEditGate.ResourceOf(document.DocumentId, document.SheetDefId, data.Stand.Period);
                await submission.Database.ExecuteSqlInterpolatedAsync(
                    $"EXEC sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0");
                var state = new ApprovalState(document.DocumentId, document.SheetDefId, data.Stand.Period);
                state.Submit(1, T0.AddMinutes(90));
                submission.ApprovalStates.Add(state);
                await submission.SaveChangesAsync();

                var during = await RunAsync(PurgeKit.On(batch: 1));
                Assert.Equal((byRun, false, SupersededSweepOutcome.SubmissionGoingOn), (during.RunIndexes, during.Complete, during.StopReason));
                Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(db, data.Superseded));
                Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(db, data.FailedOld));

                await transaction.CommitAsync();
            }

            var after = await RunAsync(PurgeKit.On(batch: 1));
            Assert.True(after.Complete);
            Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(db, data.Superseded));

            // Given up: the run goes, and nothing is left for the other tests of this database.
            var returned = await db.ApprovalStates.SingleAsync(a => a.DocumentId == document.DocumentId);
            returned.Reject(1, "again", T0.AddHours(5));
            await db.SaveChangesAsync();
            await RunAsync(PurgeKit.On());
            Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(db, data.Superseded));
        }
        finally
        {
            if (!byRun)
            {
                await ExecuteAsync("""
                    CREATE NONCLUSTERED INDEX IX_CalculationStep_Run ON calc.CalculationStep (CalculationRunId)
                        WITH (DATA_COMPRESSION = PAGE) ON ps_ByPeriodKey (PeriodKey);
                    """);
            }
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Невідомий_статус_зупиняє_прохід_у_обох_режимах_і_нічого_не_видаляє()
    {
        var data = await ArrangeAsync(202603);
        var weird = await AddRunWithRowsAsync(data.Stand, "Weird", T0.AddHours(5), 1, 1, 1);

        foreach (var deleteEnabled in new[] { false, true })
        {
            var outcome = await RunAsync(PurgeKit.On() with { DeleteEnabled = deleteEnabled });
            Assert.Equal(SupersededSweepOutcome.AbortedMode, outcome.Mode);
            Assert.Contains("Weird", outcome.AbortReason, StringComparison.Ordinal);
            Assert.Equal(1, outcome.StatusHistogram["Weird"]);
        }

        await using var db = data.Stand.Builder.CreateContext();
        Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(db, data.Superseded));
        Assert.Equal((1, 1, 1), await PurgeKit.CountsAsync(db, weird));

        // Прибрати за собою: інакше «невідомий» статус зупиняв би і сусідні тести цієї бази.
        await db.CalculationRuns.Where(r => r.Id == weird).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, "Failed"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогін_без_періоду_у_статусі_Failed_прибирається_нульова_партиція()
    {
        var data = await ArrangeAsync(202604);
        await using var db = data.Stand.Builder.CreateContext();
        var legacy = await PurgeKit.AddRunAsync(db, data.Stand, "Superseded", T0, documentScoped: false, noPeriod: true);
        await PurgeKit.InsertRowsAsync(db, data.Stand, legacy, 3, 1, 1, "Z", period: 0);

        var outcome = await RunAsync(PurgeKit.On(batch: 2));

        Assert.True(outcome.Complete);
        Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(db, legacy));
        Assert.False(await PurgeKit.RunExistsAsync(db, legacy));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task При_FULL_recovery_і_заповненому_журналі_прохід_зупиняється_а_потім_продовжує()
    {
        var data = await ArrangeAsync(202605);
        await SetRecoveryAsync("FULL");
        try
        {
            var options = PurgeKit.On(batch: 2) with { LogPauseSeconds = 0, MaxLogPauses = 1 };

            var stopped = await RunAsync(options, logUsed: _ => Task.FromResult<double?>(95));
            Assert.False(stopped.Complete);
            Assert.Equal("logFull", stopped.StopReason);
            Assert.Equal("FULL", stopped.RecoveryModel);

            // ✎ H2: журнал перевіряється ще ДО першого пакета.
            Assert.Equal(0, stopped.Batches);

            var resumed = await RunAsync(options, logUsed: _ => Task.FromResult<double?>(10));
            Assert.True(resumed.Complete);

            await using var db = data.Stand.Builder.CreateContext();
            Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(db, data.Superseded));
        }
        finally
        {
            await SetRecoveryAsync("SIMPLE");
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Перебудова_після_повного_прибирання_виконується_за_прапорцем()
    {
        await ArrangeAsync(202606);

        var outcome = await RunAsync(PurgeKit.On() with { RebuildAfter = true });

        Assert.True(outcome.Complete);
        Assert.True(outcome.Rebuilt);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task ExecuteAsync_пише_журнал_обслуговування_за_режимами()
    {
        var data = await ArrangeAsync(202607);

        async Task<string> RunJobAsync(Dictionary<string, string?> settings)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            await using (var db = data.Stand.Builder.CreateContext())
            {
                var job = new SupersededResultsSweepJob(
                    db, new TestClock(LocalToUtc(T0.Date.AddHours(3))), configuration,
                    NullLogger<SupersededResultsSweepJob>.Instance);
                await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            }

            await using var verify = data.Stand.Builder.CreateContext();
            var run = await verify.MaintenanceRuns.AsNoTracking()
                .Where(r => r.JobCode == SupersededResultsSweepJob.Code)
                .OrderByDescending(r => r.Id)
                .FirstAsync();
            Assert.Equal("Succeeded", run.Status);
            return run.DetailsJson!;
        }

        // Явно вимкнено: нічого не лічить і не видаляє.
        Assert.Contains(
            "\"mode\":\"disabled\"",
            await RunJobAsync(new() { [SupersededPurgeOptions.EnabledKey] = "false" }),
            StringComparison.Ordinal);

        // Увімкнено, DeleteEnabled=false: лише dry-run.
        Assert.Contains(
            "\"mode\":\"dryRun\"",
            await RunJobAsync(new()
            {
                [SupersededPurgeOptions.EnabledKey] = "true",
                [SupersededPurgeOptions.DeleteEnabledKey] = "false",
            }),
            StringComparison.Ordinal);
        await using (var db = data.Stand.Builder.CreateContext())
        {
            Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(db, data.Superseded));
        }

        // ✎ D-560: без жодного ключа (служба EcrWorker не читає appsettings.json Api) - увімкнено й видаляє.
        var details = await RunJobAsync(new());
        Assert.Contains("\"mode\":\"delete\"", details, StringComparison.Ordinal);
        Assert.Contains("\"calc.CalculationRun\":1", details, StringComparison.Ordinal);
        await using var after = data.Stand.Builder.CreateContext();
        Assert.Equal((0, 0, 0), await PurgeKit.CountsAsync(after, data.Superseded));
        Assert.False(await PurgeKit.RunExistsAsync(after, data.Superseded));
    }

    /// <summary>
    /// ✎ D-560 (H1): накопичене видаляється ЛИШЕ в нічному вікні (місцевий час сервера) і не більше одного проходу
    /// видалення за вікно. Поза вікном (наздоганяння на старті служби вдень) і другий прохід у тому самому вікні — лише
    /// лічать (<c>deleteDeferred</c>); прохід, що дійшов до кінця вікна, зупиняється (<c>windowEnd</c>).
    /// Мутація: прибрати перевірку вікна в <c>DeleteGateAsync</c> - денний прохід видаляє, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Видалення_лише_в_нічному_вікні_і_один_прохід_за_ніч()
    {
        var data = await ArrangeAsync(202702);
        var night = T0.Date.AddDays(10);

        async Task<string> RunJobAsync(DateTime localTime)
        {
            await using (var db = data.Stand.Builder.CreateContext())
            {
                var job = new SupersededResultsSweepJob(
                    db, new TestClock(LocalToUtc(localTime)), new ConfigurationBuilder().Build(),
                    NullLogger<SupersededResultsSweepJob>.Instance);
                await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            }

            await using var verify = data.Stand.Builder.CreateContext();
            return (await verify.MaintenanceRuns.AsNoTracking()
                .Where(r => r.JobCode == SupersededResultsSweepJob.Code)
                .OrderByDescending(r => r.Id)
                .FirstAsync()).DetailsJson!;
        }

        // Удень (наздоганяння на старті служби): лише лічить, нічого не видалено.
        var day = await RunJobAsync(night.AddHours(13));
        Assert.Contains("\"mode\":\"dryRun\"", day, StringComparison.Ordinal);
        Assert.Contains("\"deleteDeferred\":\"outsideWindow\"", day, StringComparison.Ordinal);
        await using (var db = data.Stand.Builder.CreateContext())
        {
            Assert.True(await PurgeKit.RunExistsAsync(db, data.Superseded));
        }

        // Уночі (03:00; вікно типово 02:15-05:00): видаляє.
        Assert.Contains("\"mode\":\"delete\"", await RunJobAsync(night.AddDays(1).AddHours(3)), StringComparison.Ordinal);
        await using (var db = data.Stand.Builder.CreateContext())
        {
            Assert.False(await PurgeKit.RunExistsAsync(db, data.Superseded));
        }

        // Другий прохід того самого вікна (04:00): нічний бюджет витрачено - лише лічить.
        var second = await RunJobAsync(night.AddDays(1).AddHours(4));
        Assert.Contains("\"deleteDeferred\":\"nightBudgetSpent\"", second, StringComparison.Ordinal);

        // Наступна ніч - знову можна.
        Assert.Contains("\"mode\":\"delete\"", await RunJobAsync(night.AddDays(2).AddHours(3)), StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Кінець_нічного_вікна_зупиняє_видалення()
    {
        var data = await ArrangeAsync(202703);

        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(database.ConnectionString).Options);
        var job = new SupersededResultsSweepJob(
            db, new TestClock(SweepNow), new ConfigurationBuilder().Build(), NullLogger<SupersededResultsSweepJob>.Instance);
        var outcome = await job.RunAsync(PurgeKit.On(), progress: null, CancellationToken.None, deleteUntilUtc: SweepNow);

        Assert.False(outcome.Complete);
        Assert.Equal(SupersededSweepOutcome.WindowEnd, outcome.StopReason);
        Assert.Equal(0, outcome.Batches);
        await using var check = data.Stand.Builder.CreateContext();
        Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(check, data.Superseded));
    }

    /// <summary>
    /// ✎ D-560 (H2): FULL (і будь-яка не-SIMPLE модель) без прочитаної заповненості журналу - СТОП до першого пакета
    /// (<c>logUnknown</c>), а не «продовжити наосліп». Мутація: повернути «null → продовжити» - тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Невідома_заповненість_журналу_зупиняє_видалення()
    {
        var data = await ArrangeAsync(202704);
        await SetRecoveryAsync("FULL");
        try
        {
            var outcome = await RunAsync(PurgeKit.On(), logUsed: _ => Task.FromResult<double?>(null));

            Assert.False(outcome.Complete);
            Assert.Equal(SupersededSweepOutcome.LogUnknown, outcome.StopReason);
            Assert.Equal(0, outcome.Batches);
            await using var db = data.Stand.Builder.CreateContext();
            Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(db, data.Superseded));
        }
        finally
        {
            await SetRecoveryAsync("SIMPLE");
        }
    }

    /// <summary>
    /// fx-purge-logfull-degraded (live 11–16.12: шість ночей <c>Succeeded</c> з 0 видалень): журнал понад поріг, а
    /// звільнити його може лише копія журналу (<c>log_reuse_wait_desc = LOG_BACKUP</c>) — паузи марні. Прохід
    /// зупиняється ОДРАЗУ (без 20 × 30 с пауз) з причиною <c>logBackupRequired</c>, нічого не видаляє.
    /// Мутація: прибрати гілку LOG_BACKUP у <c>WaitForLogAsync</c> — прохід чекає паузу й дає <c>logFull</c>, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Журнал_що_чекає_копії_журналу_зупиняє_прохід_одразу_з_причиною_logBackupRequired()
    {
        var data = await ArrangeAsync(202708);
        await SetRecoveryAsync("FULL");
        try
        {
            var options = PurgeKit.On() with { LogPauseSeconds = 30, MaxLogPauses = 20 };
            var watch = System.Diagnostics.Stopwatch.StartNew();

            var outcome = await RunAsync(options, logUsed: _ => Task.FromResult<double?>(97), logReuseWait: "LOG_BACKUP");

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"прохід чекав {watch.Elapsed}");
            Assert.False(outcome.Complete);
            Assert.Equal(SupersededSweepOutcome.LogBackupRequired, outcome.StopReason);
            Assert.Equal(0, outcome.Batches);
            Assert.True(outcome.LogBlocked);
            await using var db = data.Stand.Builder.CreateContext();
            Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(db, data.Superseded));
        }
        finally
        {
            await SetRecoveryAsync("SIMPLE");
        }
    }

    /// <summary>
    /// fx-purge-logfull-degraded: прохід, який мав що видаляти, але зупинився на журналі, — не <c>Succeeded</c>, а
    /// <c>Degraded</c> (і з причиною <c>logBackupRequired</c>, і з загальною <c>logFull</c>, коли журнал тримає інше).
    /// Мутація: повернути «Degraded лише для aborted» у <c>ExecuteAsync</c> — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Зупинка_на_журналі_закриває_прохід_як_Degraded()
    {
        var data = await ArrangeAsync(202709);
        await SetRecoveryAsync("FULL");
        try
        {
            var backup = await ExecuteAtNightAsync(data.Stand, 40, [], used: 97, reuseWait: "LOG_BACKUP");
            Assert.Equal("Degraded", backup.Status);
            Assert.Contains("\"stopReason\":\"logBackupRequired\"", backup.Details, StringComparison.Ordinal);

            var full = await ExecuteAtNightAsync(
                data.Stand,
                41,
                new()
                {
                    [SupersededPurgeOptions.LogPauseSecondsKey] = "0",
                    [SupersededPurgeOptions.MaxLogPausesKey] = "1",
                },
                used: 97,
                reuseWait: "ACTIVE_TRANSACTION");
            Assert.Equal("Degraded", full.Status);
            Assert.Contains("\"stopReason\":\"logFull\"", full.Details, StringComparison.Ordinal);

            await using var db = data.Stand.Builder.CreateContext();
            Assert.Equal((3, 2, 2), await PurgeKit.CountsAsync(db, data.Superseded));
        }
        finally
        {
            await SetRecoveryAsync("SIMPLE");
        }
    }

    /// <summary>
    /// Огляд L #1295 (HIGH): наздоганяння на старті і щогодинний тік — різні задачі Quartz, і незавершений прохід
    /// видалення бюджет ночі не бачить (подробиці пишуться в кінці). Тепер прохід видалення тримає ексклюзивний
    /// <c>sp_getapplock</c> (<see cref="SupersededResultsSweepJob.DeleteLockResource"/>): другий прохід, поки лок у
    /// когось, нічого не лічить і не видаляє (<c>busy</c>), без помилки, і бюджет ночі не витрачає.
    /// Мутація: не брати лок — другий прохід видаляє, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Другий_одночасний_прохід_не_видаляє_а_виходить_busy()
    {
        var data = await ArrangeAsync(202710);
        var night = T0.Date.AddDays(20);

        await using (var held = await SqlDistributedLock.TryAcquireAsync(
                         database.ConnectionString, SupersededResultsSweepJob.DeleteLockResource, CancellationToken.None))
        {
            Assert.NotNull(held);
            var (status, details) = await ExecuteAtAsync(data.Stand, night.AddHours(3), []);
            Assert.Equal("Succeeded", status);
            Assert.Contains("\"deleteDeferred\":\"busy\"", details, StringComparison.Ordinal);
            Assert.DoesNotContain("\"mode\":\"delete\"", details, StringComparison.Ordinal);
            await using var db = data.Stand.Builder.CreateContext();
            Assert.True(await PurgeKit.RunExistsAsync(db, data.Superseded));
        }

        // Лок звільнено — наступний тік ТОГО САМОГО вікна видаляє (busy бюджет не витратив).
        var (_, next) = await ExecuteAtAsync(data.Stand, night.AddHours(4), []);
        Assert.Contains("\"mode\":\"delete\"", next, StringComparison.Ordinal);
        await using var after = data.Stand.Builder.CreateContext();
        Assert.False(await PurgeKit.RunExistsAsync(after, data.Superseded));
    }

    /// <summary>
    /// Огляд L #1295 (MED, D-562 «спершу перерахунок, потім прибирання»): поки йде перерахунок/розрахунок (живий рядок
    /// <c>itg.JobProgress</c> задачі розрахунку), прохід видалення не стартує — відкладено до наступного тіку
    /// (<c>calcRunning</c>), бюджет не витрачено. Мутація: прибрати перевірку — прохід видаляє, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Поки_йде_перерахунок_видалення_відкладено_до_наступного_тіку()
    {
        var data = await ArrangeAsync(202711);
        var night = T0.Date.AddDays(22);
        var jobId = $"sweep-test-{Guid.NewGuid():N}";
        await using (var db = data.Stand.Builder.CreateContext())
        {
            db.JobProgresses.Add(new JobProgress(jobId, JobListKinds.RecalculationJobCode, LocalToUtc(night.AddHours(3)).AddMinutes(-1)));
            await db.SaveChangesAsync();
        }

        try
        {
            var (_, busy) = await ExecuteAtAsync(data.Stand, night.AddHours(3), []);
            Assert.Contains("\"deleteDeferred\":\"calcRunning\"", busy, StringComparison.Ordinal);
            await using (var db = data.Stand.Builder.CreateContext())
            {
                Assert.True(await PurgeKit.RunExistsAsync(db, data.Superseded));
            }
        }
        finally
        {
            await using var db = data.Stand.Builder.CreateContext();
            await db.JobProgresses.Where(j => j.JobId == jobId).ExecuteDeleteAsync();
        }

        // Перерахунок завершився — наступний тік того самого вікна видаляє.
        var (_, next) = await ExecuteAtAsync(data.Stand, night.AddHours(4), []);
        Assert.Contains("\"mode\":\"delete\"", next, StringComparison.Ordinal);
        await using var after = data.Stand.Builder.CreateContext();
        Assert.False(await PurgeKit.RunExistsAsync(after, data.Superseded));
    }

    /// <summary>
    /// Повторна перевірка #1295 (MED): збій ПІСЛЯ взяття лока (повторний бюджет / перевірка розрахунку) не лишає
    /// сесійний applock висіти на відкритому з'єднанні — інакше кожен наступний прохід виходив би <c>busy</c> до
    /// перезапуску. Мутація: перевірки поза try/finally лока — лок не звільнено, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Збій_після_взяття_лока_звільняє_лок()
    {
        var data = await ArrangeAsync(202712);
        var night = T0.Date.AddDays(24);

        await using (var db = new EcrDbContext(
                         new DbContextOptionsBuilder<EcrDbContext>()
                             .UseSqlServer(database.ConnectionString)
                             .AddInterceptors(new FailOnJobProgressQuery())
                             .Options))
        {
            var job = new SupersededResultsSweepJob(
                db, new TestClock(LocalToUtc(night.AddHours(3))), new ConfigurationBuilder().Build(),
                NullLogger<SupersededResultsSweepJob>.Instance);
            var error = await Record.ExceptionAsync(
                () => job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None));
            Assert.IsType<InvalidOperationException>(error);
        }

        await using (var again = await SqlDistributedLock.TryAcquireAsync(
                         database.ConnectionString, SupersededResultsSweepJob.DeleteLockResource, CancellationToken.None))
        {
            Assert.NotNull(again);
        }

        await using var after = data.Stand.Builder.CreateContext();
        Assert.True(await PurgeKit.RunExistsAsync(after, data.Superseded));
    }

    /// <summary>Падає на запиті до <c>itg.JobProgress</c> (перевірка «йде розрахунок» — уже під локом).</summary>
    private sealed class FailOnJobProgressQuery : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>>
            ReaderExecutingAsync(
                System.Data.Common.DbCommand command,
                Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
                CancellationToken cancellationToken = default)
            => command.CommandText.Contains("[JobProgress]", StringComparison.Ordinal)
                ? throw new InvalidOperationException("injected: JobProgress query failed")
                : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object>> ScalarExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
            => command.CommandText.Contains("[JobProgress]", StringComparison.Ordinal)
                ? throw new InvalidOperationException("injected: JobProgress query failed")
                : base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    /// <summary>Запуск задачі в місцевий момент <paramref name="local"/>; статус і подробиці запису журналу.</summary>
    private static async Task<(string Status, string Details)> ExecuteAtAsync(
        PurgeStand stand, DateTime local, Dictionary<string, string?> settings)
    {
        await using (var db = stand.Builder.CreateContext())
        {
            var job = new SupersededResultsSweepJob(
                db, new TestClock(LocalToUtc(local)), new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                NullLogger<SupersededResultsSweepJob>.Instance);
            await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        await using var verify = stand.Builder.CreateContext();
        var run = await verify.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == SupersededResultsSweepJob.Code)
            .OrderByDescending(r => r.Id)
            .FirstAsync();
        return (run.Status, run.DetailsJson!);
    }

    /// <summary>
    /// ✎ integ-job-windows-screen (AC-2): вікно, задане на екрані «Фонові задачі», діє НАЖИВО — задача читає його з
    /// <see cref="IJobWindowSettings"/> на кожному проході, без перезапуску служби; ключ конфігурації — лише початкове.
    /// Мутація: <c>WithLiveWindowAsync</c> повертає налаштування з конфігурації — прохід о 13:00 лише лічить, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Вікно_з_екрана_діє_наживо_без_перезапуску()
    {
        var data = await ArrangeAsync(202706);
        var night = T0.Date.AddDays(20);
        var definition = Ecr.Application.Health.JobWindows.JobWindowCatalog.Find(SupersededResultsSweepJob.Code)!;
        var windows = Substitute.For<IJobWindowSettings>();
        windows.GetAsync(definition, Arg.Any<CancellationToken>()).Returns(
            Ecr.Application.Health.JobWindows.JobWindowCatalog.Resolve(definition, "12:00-14:00", null));

        async Task<string> RunJobAsync(DateTime localTime)
        {
            await using (var db = data.Stand.Builder.CreateContext())
            {
                var job = new SupersededResultsSweepJob(
                    db, new TestClock(LocalToUtc(localTime)), new ConfigurationBuilder().Build(),
                    NullLogger<SupersededResultsSweepJob>.Instance, windows: windows);
                await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
            }

            await using var verify = data.Stand.Builder.CreateContext();
            return (await verify.MaintenanceRuns.AsNoTracking()
                .Where(r => r.JobCode == SupersededResultsSweepJob.Code)
                .OrderByDescending(r => r.Id)
                .FirstAsync()).DetailsJson!;
        }

        // 03:00 — у вікні з конфігурації (02:15-05:00), але поза вікном з екрана: лише лічить.
        Assert.Contains("\"deleteDeferred\":\"outsideWindow\"", await RunJobAsync(night.AddHours(3)), StringComparison.Ordinal);

        // 13:00 — у вікні з екрана: видаляє.
        Assert.Contains("\"mode\":\"delete\"", await RunJobAsync(night.AddHours(13)), StringComparison.Ordinal);
        await using var after = data.Stand.Builder.CreateContext();
        Assert.False(await PurgeKit.RunExistsAsync(after, data.Superseded));
    }

    /// <summary>Місцевий час сервера → UTC (нічне вікно рахується в місцевому часі).</summary>
    private static DateTime LocalToUtc(DateTime local)
        => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeZoneInfo.Local);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Перевірка_узгодженості_бачить_рядки_неактуальних_прогонів_лише_коли_прибирання_увімкнено()
    {
        var data = await ArrangeAsync(202608);

        // ✎ Аудит live 12.11: правило лічить лише рядки прогонів, неактуальних уже на старті останнього успішного
        // прибирання (див. `ConsistencyCheckJob.NonCurrentRunRowsAsync`). Тож щоб правило мало що доводити, у журналі
        // має бути завершене прибирання ПІСЛЯ прогонів цього стенду (T0…T0+3h) — інакше тест перевіряв би не правило,
        // а годинник. Без цього рядка тест і на старому коді, і на новому залежав би від сусідніх тестів класу.
        await AddCompletedSweepAsync(data.Stand, T0.AddDays(1));

        Assert.False(await HasNonCurrentIssueAsync(data.Stand, purgeEnabled: false));
        Assert.True(await HasNonCurrentIssueAsync(data.Stand, purgeEnabled: true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Перевірка_узгодженості_не_лічить_прогони_витіснені_після_останнього_прибирання()
    {
        // ⛔ Аудит live 12.11: 30.10 перевірка й прибирання стартували одним cron за 10 мс, і перевірка порахувала
        // рядки, які прибирання саме видаляло, — сім знахідок, неправдивих уже за секунду. Так само ручний запуск
        // посеред перерахунку бачив щойно витіснений прогін. Рядок, якого прибирання ще не мало шансу побачити, —
        // не порушення. RED до фіксу: знахідка з'являлась і тут.
        var data = await ArrangeAsync(202609);

        // Прибирання пройшло, а ПІСЛЯ нього новіший прогін того самого проєкту й періоду витіснив попередні.
        await AddCompletedSweepAsync(data.Stand, T0.AddDays(20));
        await AddRunWithRowsAsync(data.Stand, "Superseded", T0.AddDays(30), 1, 1, 1, documentScoped: false);

        Assert.False(await HasNonCurrentIssueAsync(data.Stand, purgeEnabled: true));

        // Зворотний бік: щойно прибирання пройшло вже ПІСЛЯ витіснення, ті самі рядки — справжня знахідка.
        await AddCompletedSweepAsync(data.Stand, T0.AddDays(40));
        Assert.True(await HasNonCurrentIssueAsync(data.Stand, purgeEnabled: true));
    }

    /// <remarks>
    /// ✎ D-560: остання (невдала) спроба, новіша за актуальний прогін, лишається свідомо - перевірка узгодженості не
    /// має називати її рядки порушенням. RED на правилі «будь-який не Current/Running».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Перевірка_узгодженості_не_лічить_Failed_новіший_за_актуальний()
    {
        var data = await ArrangeAsync(202701);
        await RunAsync(PurgeKit.On());
        await AddCompletedSweepAsync(data.Stand, T0.AddDays(20));

        await using (var db = data.Stand.Builder.CreateContext())
        {
            Assert.Equal((1, 1, 1), await PurgeKit.CountsAsync(db, data.FailedNew));
        }

        Assert.False(await HasNonCurrentIssueAsync(data.Stand, purgeEnabled: true));
    }

    /// <remarks>
    /// ✎ fx-calc-issues-purge AC-1 (огляд #1173, MED): прогони суб'єктів не мають проєкту (<c>ProjectId</c> NULL), і EF з
    /// C#-семантикою NULL зводив <c>ProjectId == ProjectId</c> у «так» для БУДЬ-ЯКИХ двох суб'єктів: <c>Failed</c> суб'єкта A
    /// вважався витісненим актуальним прогоном суб'єкта B — хибна знахідка (прибирання його не чіпає). Той самий суб'єкт —
    /// справжня знахідка. Мутація: прибрати <c>CalcSubjectId == CalcSubjectId</c> у <c>SettledNonCurrentRuns</c> — червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-calc-issues-purge AC-1")]
    public async Task Перевірка_узгодженості_не_зводить_прогони_різних_суб_єктів()
    {
        // Чиста база (прохід глобальний) і свій період без документних прогонів.
        SupersededSweepOutcome normalized;
        do
        {
            normalized = await RunAsync(PurgeKit.On(batch: 500));
        }
        while (!normalized.Complete);

        var stand = await PurgeKit.ArrangeAsync(database.ConnectionString, 202705);
        int subjectA, subjectB;
        await using (var db = stand.Builder.CreateContext())
        {
            subjectA = await PurgeKit.AddSubjectAsync(db, stand);
            subjectB = await PurgeKit.AddSubjectAsync(db, stand);
            await PurgeKit.AddSubjectRunAsync(db, stand, subjectA, "Failed", T0.AddHours(-1), results: 2, issues: 0);
            await PurgeKit.AddSubjectRunAsync(db, stand, subjectB, "Current", T0, results: 1, issues: 0);
        }

        await AddCompletedSweepAsync(stand, T0.AddDays(20));

        // Актуальний лише в іншого суб'єкта: Failed суб'єкта A — остання спроба свого ланцюга, не знахідка.
        Assert.False(await HasNonCurrentIssueAsync(stand, purgeEnabled: true));

        // Той самий суб'єкт має новіший актуальний — рядки Failed уже неактуальні: знахідка.
        await using (var db = stand.Builder.CreateContext())
        {
            await PurgeKit.AddSubjectRunAsync(db, stand, subjectA, "Current", T0.AddMinutes(30), results: 1, issues: 0);
        }

        Assert.True(await HasNonCurrentIssueAsync(stand, purgeEnabled: true));
    }

    /// <summary>The run of a submission that waits for its decision is kept on purpose: no finding until the sheet is returned.</summary>
    [Theory]
    [InlineData(202707, true)]
    [InlineData(202806, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task The_kept_run_of_a_submission_is_not_a_finding(int period, bool ofDocument)
    {
        var stand = await PurgeKit.ArrangeAsync(database.ConnectionString, period);
        await using (var db = stand.Builder.CreateContext())
        {
            var kept = await PurgeKit.AddRunAsync(db, stand, "Superseded", T0, documentScoped: ofDocument);
            await PurgeKit.InsertRowsAsync(db, stand, kept, results: 2, steps: 1, inputs: 1, "KEPT");
            var state = new Ecr.Domain.Entities.Workflow.ApprovalState(stand.Document.DocumentId, stand.Document.SheetDefId, stand.Period);
            state.Submit(1, T0.AddMinutes(10));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            await PurgeKit.AddRunAsync(db, stand, "Current", T0.AddMinutes(30));
        }

        await AddCompletedSweepAsync(stand, T0.AddDays(20));
        Assert.False(await HasNonCurrentIssueAsync(stand, purgeEnabled: true));

        await using (var db = stand.Builder.CreateContext())
        {
            (await db.ApprovalStates.SingleAsync(a => a.DocumentId == stand.Document.DocumentId)).Reject(1, "again", T0.AddDays(1));
            await db.SaveChangesAsync();
        }

        Assert.True(await HasNonCurrentIssueAsync(stand, purgeEnabled: true));
    }

    /// <summary>Запускає перевірку узгодженості й каже, чи є ВІДКРИТА знахідка NON_CURRENT_RUN_ROWS періоду стенду.</summary>
    /// <param name="stand">Стенд.</param>
    /// <param name="purgeEnabled">Значення <c>Calculations:SupersededPurge:Enabled</c>.</param>
    private static async Task<bool> HasNonCurrentIssueAsync(PurgeStand stand, bool purgeEnabled)
    {
        await using (var db = stand.Builder.CreateContext())
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [SupersededPurgeOptions.EnabledKey] = purgeEnabled ? "true" : "false",
                })
                .Build();
            var job = new ConsistencyCheckJob(
                db, Substitute.For<IOrphanScanner>(), new TestClock(T0.AddDays(60)), Substitute.For<IConsistencyMetrics>(),
                configuration);
            await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        await using var verify = stand.Builder.CreateContext();
        return await verify.Database
            .SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM aud.ConsistencyIssue
                 WHERE RuleCode = {ConsistencyCheckJob.NonCurrentRunRowsRule} AND EntityId = {stand.Period}
                   AND ResolvedAt IS NULL
                """)
            .SingleAsync() > 0;
    }

    /// <summary>Записує в журнал обслуговування завершений успішний прохід прибирання, що стартував <paramref name="at"/>.</summary>
    private static async Task AddCompletedSweepAsync(PurgeStand stand, DateTime at)
    {
        await using var db = stand.Builder.CreateContext();
        var run = new MaintenanceRun(SupersededResultsSweepJob.Code, at);
        run.Complete("Succeeded", "{\"mode\":\"delete\",\"complete\":true}", at.AddMinutes(1));
        db.MaintenanceRuns.Add(run);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// I24: numbers of a copy of a sheet that was deleted before its deletion took them along. They go in portions, never in an approved or an
    /// archived month; a number whose table is there and one that does not say its table stay, and the second pass finds nothing.
    /// </summary>
    /// <remarks>Mutation: take one of the conditions out of <c>OfDeletedTablesSql</c> - the case of that month is red.</remarks>
    [Theory]
    [InlineData(202611, "SELECT 1", 3, 0)]
    [InlineData(202612, "INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId, Status, ApprovedAt) VALUES ({0}, {1}, {2}, NULL, 2, '2026-10-28')", 0, 3)]
    [InlineData(202701, "UPDATE doc.Project SET Status = 4 WHERE Id = {3}", 0, 0)]
    [InlineData(
        202702,
        "INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId) "
        + "SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId FROM doc.TableInstance WHERE PeriodKey = {2} AND DocumentId = {0}",
        0, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I24")]
    public async Task Numbers_of_deleted_tables_go_in_portions_and_only_in_open_months(int period, string state, int expected, int kept)
    {
        var keptBefore = KeptOfDeletedTables(await RunAsync(PurgeKit.On() with { DeleteEnabled = false }));
        var (stand, run) = await ArrangeDeletedTableAsync(period);
        await ExecuteAsync(string.Format(
            System.Globalization.CultureInfo.InvariantCulture, state, stand.Document.DocumentId, stand.Document.SheetDefId, period, stand.Document.ProjectId));

        var counted = await RunAsync(PurgeKit.On(batch: 2) with { DeleteEnabled = false });
        Assert.Equal((expected, keptBefore + kept), (OfDeletedTables(counted), KeptOfDeletedTables(counted)));
        Assert.Equal(5, await ResultsOfAsync(stand, run));

        var first = await RunAsync(PurgeKit.On(batch: 2));
        Assert.Equal((expected, true), (OfDeletedTables(first), first.Complete));
        Assert.Equal(expected == 0 ? 0 : 2, first.Batches);
        Assert.Equal(5 - expected, await ResultsOfAsync(stand, run));

        var second = await RunAsync(PurgeKit.On(batch: 2));
        Assert.Equal((0, 0, true), (OfDeletedTables(second), second.Batches, second.Complete));
        Assert.Equal(keptBefore + kept, KeptOfDeletedTables(second));
    }

    /// <summary>
    /// Numbers that stay because a sheet of the month is approved are told: the result of the job says how many and what to do, its record in which
    /// document and month. After the sheet is returned to work the next pass removes them and says nothing of them.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I24")]
    public async Task Numbers_kept_in_an_approved_month_are_told_until_the_sheet_is_returned()
    {
        const int period = 202704;
        var keptBefore = KeptOfDeletedTables(await RunAsync(PurgeKit.On() with { DeleteEnabled = false }));
        var (stand, run) = await ArrangeDeletedTableAsync(period);
        await using var db = stand.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId, Status, ApprovedAt)
            VALUES ({stand.Document.DocumentId}, {stand.Document.SheetDefId}, {period}, NULL, 2, '2026-10-28')
            """);

        string? message = null;
        var progress = Substitute.For<IJobProgress>();
        _ = progress.ReportAsync(100, Arg.Do<string?>(m => message = m), Arg.Any<CancellationToken>());
        var job = new SupersededResultsSweepJob(
            db, new TestClock(LocalToUtc(T0.Date.AddDays(80).AddHours(3))), new ConfigurationBuilder().Build(),
            NullLogger<SupersededResultsSweepJob>.Instance, _ => Task.FromResult<double?>(10), _ => Task.FromResult<string?>("NOTHING"));
        await job.ExecuteAsync(null, progress, CancellationToken.None);

        var said = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "jobs.supersededResultsSweep.kept",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["count"] = (keptBefore + 3).ToString(System.Globalization.CultureInfo.InvariantCulture),
            }));
        Assert.Equal(said, message);
        var details = await db.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == SupersededResultsSweepJob.Code).OrderByDescending(r => r.Id).Select(r => r.DetailsJson).FirstAsync();
        Assert.Contains($"{{\"documentId\":{stand.Document.DocumentId},\"periodKey\":{period},\"results\":3}}", details, StringComparison.Ordinal);
        Assert.Equal(5, await ResultsOfAsync(stand, run));

        await db.Database.ExecuteSqlAsync($"UPDATE wf.ApprovalState SET Status = 0, ApprovedAt = NULL WHERE DocumentId = {stand.Document.DocumentId}");
        var next = await RunAsync(PurgeKit.On());
        Assert.Equal((3, keptBefore), (OfDeletedTables(next), KeptOfDeletedTables(next)));
        Assert.Equal(2, await ResultsOfAsync(stand, run));
    }

    /// <summary>The month is approved while the pass is going on: the deletion waits for the approval and then leaves the month as it is.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I24")]
    public async Task A_month_approved_during_the_pass_keeps_its_numbers()
    {
        var (stand, run) = await ArrangeDeletedTableAsync(202703);
        await using var approving = stand.Builder.CreateContext();
        await using var approval = await approving.Database.BeginTransactionAsync();
        await approving.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId, Status, ApprovedAt)
            VALUES ({stand.Document.DocumentId}, {stand.Document.SheetDefId}, {202703}, NULL, 2, '2026-10-28')
            """);

        var pass = RunAsync(PurgeKit.On());
        await Task.Delay(TimeSpan.FromSeconds(2));
        await approval.CommitAsync();

        Assert.Equal(0, OfDeletedTables(await pass));
        Assert.Equal(5, await ResultsOfAsync(stand, run));
    }

    /// <summary>A present run of a document: three numbers of a table that is no more, one of a table that is there, one that says no table.</summary>
    private async Task<(PurgeStand Stand, long Run)> ArrangeDeletedTableAsync(int period)
    {
        _ = await ArrangeAsync(period);
        await RunAsync(PurgeKit.On());
        var stand = await PurgeKit.ArrangeAsync(database.ConnectionString, period);
        var run = await AddRunWithRowsAsync(stand, "Current", T0, 5, 0, 0);
        await using var db = stand.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE calc.CalculationResult
               SET TableInstanceId = CASE WHEN SourceRowKey IN (N'R-1', N'R-2', N'R-3') THEN {stand.Document.TableInstanceId + 1_000_000_000}
                                          WHEN SourceRowKey = N'R-4' THEN {stand.Document.TableInstanceId} END
             WHERE CalculationRunId = {run}
            """);
        return (stand, run);
    }

    /// <summary>What the pass says about them in the record of the job.</summary>
    private static int OfDeletedTables(SupersededSweepOutcome outcome) => NumberOf(outcome, "resultsOfDeletedTables");

    /// <summary>Those the pass leaves because a sheet of the month is approved; other tests of the class leave some, so it is compared.</summary>
    private static int KeptOfDeletedTables(SupersededSweepOutcome outcome) => NumberOf(outcome, "resultsOfDeletedTablesKept");

    private static int NumberOf(SupersededSweepOutcome outcome, string property)
    {
        using var details = System.Text.Json.JsonDocument.Parse(outcome.ToJson());
        return details.RootElement.TryGetProperty(property, out var count) ? count.GetInt32() : -1;
    }

    private static async Task<int> ResultsOfAsync(PurgeStand stand, long run)
    {
        await using var db = stand.Builder.CreateContext();
        return await db.CalculationResults.AsNoTracking().CountAsync(r => r.CalculationRunId == run);
    }

    private async Task<SupersededSweepOutcome> RunAsync(
        SupersededPurgeOptions options, Func<CancellationToken, Task<double?>>? logUsed = null, DateTime? now = null,
        string? logReuseWait = "NOTHING")
    {
        await using var db = new Ecr.Infrastructure.Persistence.EcrDbContext(
            new DbContextOptionsBuilder<Ecr.Infrastructure.Persistence.EcrDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
        var job = new SupersededResultsSweepJob(
            db, new TestClock(now ?? SweepNow), new ConfigurationBuilder().Build(),
            NullLogger<SupersededResultsSweepJob>.Instance, logUsed, _ => Task.FromResult(logReuseWait));
        return await job.RunAsync(options, progress: null, CancellationToken.None);
    }

    /// <summary>
    /// Нічний запуск задачі (03:00 місцевого) з підставленою заповненістю журналу і причиною, що його тримає;
    /// повертає статус і подробиці запису <c>MaintenanceRun</c>.
    /// </summary>
    private async Task<(string Status, string Details)> ExecuteAtNightAsync(
        PurgeStand stand, int night, Dictionary<string, string?> settings, double used, string? reuseWait)
    {
        await using (var db = stand.Builder.CreateContext())
        {
            var job = new SupersededResultsSweepJob(
                db, new TestClock(LocalToUtc(T0.Date.AddDays(night).AddHours(3))),
                new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                NullLogger<SupersededResultsSweepJob>.Instance,
                _ => Task.FromResult<double?>(used),
                _ => Task.FromResult(reuseWait));
            await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        await using var verify = stand.Builder.CreateContext();
        var run = await verify.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == SupersededResultsSweepJob.Code)
            .OrderByDescending(r => r.Id)
            .FirstAsync();
        return (run.Status, run.DetailsJson!);
    }

    /// <summary>Завершення перерахунку як у задачі: перемикання актуальності + швидкий шлях прибирання після коміту.</summary>
    private static async Task CompleteAsync(PurgeStand stand, long runId, CancellationToken ct)
    {
        await using var db = stand.Builder.CreateContext();
        var clock = new TestClock(SweepNow);

        var handler = new Ecr.Application.Calculations.RunCalculationHandler(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock, purgeOptions: PurgeKit.On()),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<Ecr.Application.Common.ICurrentUser>(),
            clock);

        await handler.CompleteAsync(runId, new Ecr.Application.Calculations.ModuleProfile(), ct);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Документ і п'ять прогонів, за зростанням Id: Failed старіший за актуальний (1/1/1, документ), Current (2/1/1,
    /// документ), Superseded (3/2/2, проєкт), Failed новіший за актуальний (1/1/1, документ), Running (2/1/1, проєкт).
    /// </summary>
    private async Task<SweepData> ArrangeAsync(int periodKey)
    {
        // Детермінована модель відновлення (нова база може бути FULL з заповненим журналом - прохід чекав би).
        await SetRecoveryAsync("SIMPLE");

        // Чиста база для порівнянь: залишки інших тестів цього класу прибрано (прохід глобальний).
        SupersededSweepOutcome normalized;
        do
        {
            normalized = await RunAsync(PurgeKit.On(batch: 500));
        }
        while (!normalized.Complete);

        var stand = await PurgeKit.ArrangeAsync(database.ConnectionString, periodKey);
        var failedOld = await AddRunWithRowsAsync(stand, "Failed", T0.AddHours(-1), 1, 1, 1);
        var current = await AddRunWithRowsAsync(stand, "Current", T0, 2, 1, 1);
        var superseded = await AddRunWithRowsAsync(stand, "Superseded", T0.AddHours(1), 3, 2, 2, documentScoped: false);
        var failedNew = await AddRunWithRowsAsync(stand, "Failed", T0.AddHours(2), 1, 1, 1);
        var running = await AddRunWithRowsAsync(stand, "Running", T0.AddHours(3), 2, 1, 1, documentScoped: false);
        return new SweepData(stand, current, superseded, failedOld, failedNew, running);
    }

    private static async Task<long> AddRunWithRowsAsync(
        PurgeStand stand, string status, DateTime at, int results, int steps, int inputs, bool documentScoped = true)
    {
        await using var db = stand.Builder.CreateContext();
        var id = await PurgeKit.AddRunAsync(db, stand, status, at, documentScoped);
        await PurgeKit.InsertRowsAsync(db, stand, id, results, steps, inputs, status[..1]);
        return id;
    }

    private async Task SetRecoveryAsync(string model)
    {
        await using var db = new Ecr.Infrastructure.Persistence.EcrDbContext(
            new DbContextOptionsBuilder<Ecr.Infrastructure.Persistence.EcrDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
        var name = await db.Database.SqlQuery<string>($"SELECT DB_NAME() AS Value").SingleAsync();
        var sql = model == "FULL"
            ? $"ALTER DATABASE [{name}] SET RECOVERY FULL"
            : $"ALTER DATABASE [{name}] SET RECOVERY SIMPLE";
        await using var master = new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString);
        await master.OpenAsync();
        await using var command = master.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record SweepData(
        PurgeStand Stand, long Current, long Superseded, long FailedOld, long FailedNew, long Running);
}
