// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationCoalesceTests.cs
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Quartz.Impl;
using Quartz.Impl.Matchers;
using Quartz.Spi;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-recalc-coalesce (рішення людини 17.12, b70 AC-3): правка під час перерахунку документа не відкладає наступний
/// перерахунок на фіксовані 5 с (<see cref="RecalculationDocumentLock.DeferDelay"/>), а зливається: на документ
/// щонайбільше 1 прогін, що йде, + 1, що чекає; він стартує, щойно лок звільнено; позначка «змінено» — у базі.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Дефект: задача, що застала лок документа, чекала 1 с і відкладалась на 5 с — правка під час автоперерахунку знімала
/// проблему за 10–17 с (копія, doc 4 рядки). Тести тримають лок «чужим прогоном» і звільняють його ЗАРАЗ ПІСЛЯ відкладення:
/// до виправлення задача стартувала через ~5 с, після — за частки секунди.
/// </para>
/// <para>
/// Мутації: (1) звільнення лока без <c>DocumentRecalcWaiters.Release</c> — червоні AC-0/AC-1/AC-U (старт лише за
/// запобіжником 15 с); (2) <c>ClearOwnAsync</c> без умови ревізії — червоний AC-3 «позначка під час прогону»;
/// (3) без позначки задачі, що не взяла лок, — той самий AC-3; (4) прибиральник без перевірки лока — червоний
/// «живий прогін в іншому інстансі»; (5) паркування без номера звільнення — червоний «звільнення до паркування».
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "ФВ-9.8")]
public sealed class RecalculationCoalesceTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // ── AC-0 / AC-1: формули після PATCH ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AC1_N_правок_під_час_прогону_дають_рівно_один_додатковий_прогін_одразу_після_звільнення_лока()
    {
        var doc = await ArrangeAsync();
        var counter = new RunCounter();
        await using var provider = Provider(services => services.AddScoped<IFormulaRecalculationJob>(sp =>
            new CountingFormulaJob(
                FormulaRecalculationDocumentLockTests.IncrementalJob(sp.GetRequiredService<EcrDbContext>(), doc), counter)));
        var (factory, quartz) = await QuartzAsync(provider);
        var held = await HoldAsync(doc);

        try
        {
            var jobs = new QuartzJobScheduler(factory);
            var target = FormulaRecalculationTarget.Of(doc.DocumentId, doc.PeriodKey.Value, 7);
            var first = await jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(target, Payload(doc), CancellationToken.None, 7);
            await quartz.Start();
            await WaitDeferredAsync(quartz, first);

            // N правок під час «чужого» прогону: кожна змінює вхід і ставить задачу — злиття в ту, що чекає.
            const int edits = 5;
            for (var i = 1; i <= edits; i++)
            {
                await SetInputAsync(doc, 30 + i);
                var again = await jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(target, Payload(doc), CancellationToken.None, 7);
                Assert.Equal(first, again);
            }

            Assert.Equal(0, counter.Completed);
            await OnlyTheReleaseCanStartItAsync(quartz, first);
            var released = Stopwatch.StartNew();
            await held.DisposeAsync();

            // ⛔ Остання правка не загублена (не 0) — і порахована одразу, а не через фіксоване відкладення.
            await WaitOutputAsync(doc, (30 + edits) * 2, released);

            // ⛔ Рівно ОДИН додатковий прогін (не N).
            await NothingLeftToRunAsync(quartz);
            Assert.Equal(1, counter.Completed);
        }
        finally
        {
            await held.DisposeAsync();
            await quartz.Shutdown(waitForJobsToComplete: false);
        }
    }

    // ── AC-U: інший шаблон / період, автоперерахунок і ручний F9 ──────────────────────────────────────────────

    public static TheoryData<int, bool> Kinds => new()
    {
        { 202611, false }, // місячний документ (HSE400), автоперерахунок після правки
        { 202612, false }, // річний документ (Land) — якір року, автоперерахунок
        { 202611, true },  // ручний «Перерахувати» (F9)
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ACU_перерахунок_документа_що_застав_лок_стартує_одразу_після_звільнення_і_зливає_постановки(
        int periodKey, bool manual)
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        var counter = new RunCounter();
        await using var provider = Provider(services => services.AddScoped<IRecalculationJob>(sp =>
            new LockingRecalculationJob(sp.GetRequiredService<EcrDbContext>(), counter)));
        var (factory, quartz) = await QuartzAsync(provider);
        var held = await HoldAsync(doc);

        try
        {
            var jobs = new QuartzJobScheduler(factory);
            var target = CalculationTrigger.AutoTargetOf(doc.DocumentId, new PeriodKey(periodKey));
            object payload = new
            {
                doc.DocumentId,
                PeriodKey = periodKey,
                TriggeredByUserId = manual ? 7 : (int?)null,
            };
            var first = await jobs.EnqueueCoalescedAsync<IRecalculationJob>(target, payload, CancellationToken.None, manual ? 7 : null);
            await quartz.Start();
            await WaitDeferredAsync(quartz, first);

            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(first, await jobs.EnqueueCoalescedAsync<IRecalculationJob>(target, payload, CancellationToken.None, manual ? 7 : null));
            }

            await OnlyTheReleaseCanStartItAsync(quartz, first);
            await held.DisposeAsync();
            await counter.FirstRun.Task.WaitAsync(Patience);
            await NothingLeftToRunAsync(quartz);
            Assert.Equal(1, counter.Completed);
        }
        finally
        {
            await held.DisposeAsync();
            await quartz.Shutdown(waitForJobsToComplete: false);
        }
    }

    /// <summary>
    /// ⛔ L-огляд #1307 (MED): власник лока — ІНШИЙ процес (сирий <c>sp_getapplock</c>, без розбудження в цьому процесі).
    /// Задача, що чекає, стартує за запобіжником 1 → 2 → 4 → 5 с — не пізніше, ніж до злиття (5 с + 1 с спроби), а не за 15 с.
    /// </summary>
    [Fact]
    public async Task Власник_лока_в_іншому_процесі_задача_стартує_не_пізніше_ніж_за_DeferDelay_після_звільнення()
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        var counter = new RunCounter();
        await using var provider = Provider(services => services.AddScoped<IRecalculationJob>(sp =>
            new LockingRecalculationJob(sp.GetRequiredService<EcrDbContext>(), counter)));
        var (factory, quartz) = await QuartzAsync(provider);
        var other = await SqlDistributedLock.AcquireAsync(
            Sql.ConnectionString, RecalculationDocumentLock.Resource(doc.DocumentId), TimeSpan.Zero, CancellationToken.None);
        Assert.NotNull(other);

        try
        {
            var jobs = new QuartzJobScheduler(factory);
            var first = await jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                CalculationTrigger.AutoTargetOf(doc.DocumentId, doc.PeriodKey),
                new { doc.DocumentId, PeriodKey = doc.PeriodKey.Value },
                CancellationToken.None);
            await quartz.Start();
            await WaitDeferredAsync(quartz, first);

            // Чужий прогін триває ще кілька секунд — запобіжник устигає вирости.
            await Task.Delay(TimeSpan.FromSeconds(6));

            // The next attempt is never further away than DeferDelay. (Read later than it was set, the distance only gets shorter.)
            var next = (await DeferredAsync(quartz, first)).GetNextFireTimeUtc();
            Assert.NotNull(next);
            Assert.True(next.Value - DateTimeOffset.UtcNow <= RecalculationDocumentLock.DeferDelay, $"next attempt at {next:O}");
            await other!.DisposeAsync(); // звільнення в іншому процесі: DocumentRecalcWaiters його не бачить

            await counter.FirstRun.Task.WaitAsync(Patience);
        }
        finally
        {
            await other!.DisposeAsync();
            await quartz.Shutdown(waitForJobsToComplete: false);
        }
    }

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(1500, 1500)]
    [InlineData(3000, 3000)]
    [InlineData(60_000, 5000)]
    public void Запобіжник_росте_від_секунди_і_не_перевищує_DeferDelay(int waitedMs, int expectedMs)
        => Assert.Equal(
            TimeSpan.FromMilliseconds(expectedMs),
            RecalculationDocumentLock.ParkBackstopAfter(TimeSpan.FromMilliseconds(waitedMs)));

    /// <summary>
    /// Рішення (L-огляд #1307, LOW): прогін, що впав, ЗНІМАЄ свою позначку — повтор дає <c>JobRetryPolicy</c>, а остаточний
    /// провал видно (<c>calc-status</c>, «Перерахувати»); позначка, лишена на провалі, змушувала б прибиральника щодві
    /// хвилини перезапускати документ, що падає детерміновано. Правка, зроблена ПІД ЧАС прогону, лишається (ревізія інша).
    /// </summary>
    [Fact]
    public async Task Провал_прогону_знімає_лише_свою_позначку_а_правку_під_час_прогону_лишає()
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        var period = doc.PeriodKey.Value;
        await using var db = Sql.CreateContext();
        await using var waiterDb = Sql.CreateContext();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var lease = await RecalculationDocumentLock.AcquireAsync(db, doc.DocumentId, TimeSpan.Zero, CancellationToken.None, [period]);
            Assert.Single(await MarksAsync(doc.DocumentId));
            throw new InvalidOperationException("прогін упав");
        });
        Assert.Empty(await MarksAsync(doc.DocumentId));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var lease = await RecalculationDocumentLock.AcquireAsync(db, doc.DocumentId, TimeSpan.Zero, CancellationToken.None, [period]);
            await Assert.ThrowsAsync<JobDeferredException>(() =>
                RecalculationDocumentLock.AcquireAsync(waiterDb, doc.DocumentId, TimeSpan.Zero, CancellationToken.None, [period]));
            throw new InvalidOperationException("прогін упав");
        });
        Assert.Single(await MarksAsync(doc.DocumentId));
        await ExecuteAsync($"DELETE FROM itg.DocumentRecalcMark WHERE DocumentId = {doc.DocumentId};");
    }

    // ── AC-3: позначка в базі ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AC3_позначка_піднята_під_час_прогону_переживає_його_і_знімається_наступним()
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        var period = doc.PeriodKey.Value;
        await using var holderDb = Sql.CreateContext();
        await using var waiterDb = Sql.CreateContext();

        var running = await RecalculationDocumentLock.AcquireAsync(holderDb, doc.DocumentId, TimeSpan.Zero, CancellationToken.None, [period]);
        Assert.NotNull(running);
        var started = Assert.Single(await MarksAsync(doc.DocumentId));

        // Правка під час прогону: задача лок не взяла — позначку піднято в базі (не в пам'яті процесу).
        var busy = await Assert.ThrowsAsync<JobDeferredException>(() =>
            RecalculationDocumentLock.AcquireAsync(waiterDb, doc.DocumentId, TimeSpan.Zero, CancellationToken.None, [period]));
        Assert.Equal(doc.DocumentId, busy.DocumentId);
        Assert.True(Assert.Single(await MarksAsync(doc.DocumentId)).Revision > started.Revision);

        // ⛔ Прогін завершився — позначка «змінено під час прогону» лишилась (процес міг би зникнути саме зараз).
        await running!.DisposeAsync();
        Assert.Single(await MarksAsync(doc.DocumentId));

        // Наступний прогін (той, що чекав) її знімає.
        var next = await RecalculationDocumentLock.AcquireAsync(waiterDb, doc.DocumentId, TimeSpan.Zero, CancellationToken.None, [period]);
        await next!.DisposeAsync();
        Assert.Empty(await MarksAsync(doc.DocumentId));
    }

    [Fact]
    public async Task AC3_після_зникнення_процесу_позначку_ставить_знову_рівно_один_прибиральник()
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        var period = doc.PeriodKey.Value;

        // Процес зник посеред прогону: позначка лишилась, лок СУБД звільнено разом із сесією.
        await OrphanMarkAsync(doc.DocumentId, period);

        var triggerA = Substitute.For<ICalculationTrigger>();
        var triggerB = Substitute.For<ICalculationTrigger>();
        await using var a = SweeperScope(triggerA);
        await using var b = SweeperScope(triggerB);

        // Два інстанси прибирають одночасно — перерахунок поставлено рівно раз (база тестів спільна: рахуємо свій документ).
        await Task.WhenAll(
            DocumentRecalcMarkSweeper.SweepOnceAsync(a, TimeSpan.FromMinutes(2), null, CancellationToken.None),
            DocumentRecalcMarkSweeper.SweepOnceAsync(b, TimeSpan.FromMinutes(2), null, CancellationToken.None));

        var call = Assert.Single(CallsFor(doc.DocumentId, triggerA, triggerB));
        Assert.Equal(new PeriodKey(period), (PeriodKey)call.GetArguments()[1]!);
        Assert.Empty(await MarksAsync(doc.DocumentId));

        // Повторний прохід нічого не ставить.
        await DocumentRecalcMarkSweeper.SweepOnceAsync(a, TimeSpan.FromMinutes(2), null, CancellationToken.None);
        Assert.Single(CallsFor(doc.DocumentId, triggerA, triggerB));
    }

    private static List<NSubstitute.Core.ICall> CallsFor(long documentId, params ICalculationTrigger[] triggers)
        => [.. triggers.SelectMany(t => t.ReceivedCalls())
            .Where(c => c.GetMethodInfo().Name == nameof(ICalculationTrigger.RequestAfterEditAsync)
                        && (long)c.GetArguments()[0]! == documentId)];

    [Fact]
    public async Task AC3_прибиральник_не_чіпає_позначку_живого_прогону_в_іншому_інстансі()
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        await OrphanMarkAsync(doc.DocumentId, doc.PeriodKey.Value);

        // Лок тримає інший інстанс (довгий прогін) — позначка не сирота.
        await using var other = await SqlDistributedLock.AcquireAsync(
            Sql.ConnectionString, RecalculationDocumentLock.Resource(doc.DocumentId), TimeSpan.Zero, CancellationToken.None);
        Assert.NotNull(other);

        var trigger = Substitute.For<ICalculationTrigger>();
        await using var scope = SweeperScope(trigger);
        await DocumentRecalcMarkSweeper.SweepOnceAsync(scope, TimeSpan.FromMinutes(2), null, CancellationToken.None);
        Assert.Single(await MarksAsync(doc.DocumentId));
        Assert.Empty(CallsFor(doc.DocumentId, trigger));
        await ExecuteAsync($"DELETE FROM itg.DocumentRecalcMark WHERE DocumentId = {doc.DocumentId};");
    }

    /// <summary>⛔ L-огляд #1307 (LOW): позначки під живими локами не займають вибірку прибиральника (старі не заступають нові).</summary>
    [Fact]
    public async Task Вибірка_прибиральника_пропускає_позначки_під_живим_локом()
    {
        var busy = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        var orphan = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        await OrphanMarkAsync(busy.DocumentId, busy.PeriodKey.Value);
        await OrphanMarkAsync(orphan.DocumentId, orphan.PeriodKey.Value);
        await using var other = await SqlDistributedLock.AcquireAsync(
            Sql.ConnectionString, RecalculationDocumentLock.Resource(busy.DocumentId), TimeSpan.Zero, CancellationToken.None);
        Assert.NotNull(other);

        try
        {
            var seen = await DocumentRecalcMarks.FindStaleAsync(Sql.ConnectionString, TimeSpan.FromMinutes(2), 10_000, CancellationToken.None);
            Assert.DoesNotContain(seen, row => row.DocumentId == busy.DocumentId);
            Assert.Contains(seen, row => row.DocumentId == orphan.DocumentId);
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.DocumentRecalcMark WHERE DocumentId IN ({busy.DocumentId}, {orphan.DocumentId});");
        }
    }

    /// <summary>⛔ L-огляд #1307 (LOW): прибиральник звільняє лок тим самим шляхом, що й прогін, — запарковані будяться.</summary>
    [Fact]
    public async Task Прибиральник_звільняючи_лок_будить_запарковані_задачі_документа()
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(columnCount: 2, rowCount: 1);
        await OrphanMarkAsync(doc.DocumentId, doc.PeriodKey.Value);
        var woke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DocumentRecalcWaiters.Park(
            doc.DocumentId, DocumentRecalcWaiters.Generation(doc.DocumentId), () => { woke.TrySetResult(); return Task.FromResult(true); });

        var claimed = await DocumentRecalcMarks.ClaimStaleAsync(
            Sql.ConnectionString, doc.DocumentId, [new DocumentRecalcMarkRow(doc.DocumentId, doc.PeriodKey.Value, 3)], CancellationToken.None);
        Assert.Single(claimed);
        await woke.Task.WaitAsync(Patience);
    }

    // ── Реєстр очікування (без бази) ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Звільнення_між_невдалою_спробою_і_паркуванням_будить_задачу_одразу()
    {
        var documentId = -Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var seen = DocumentRecalcWaiters.Generation(documentId);
        DocumentRecalcWaiters.Release(documentId); // лок звільнили, поки задача ще не запаркувалась

        var woke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DocumentRecalcWaiters.Park(documentId, seen, () => { woke.TrySetResult(); return Task.FromResult(true); });
        await woke.Task.WaitAsync(Patience);
        Assert.Equal(0, DocumentRecalcWaiters.ParkedCount(documentId));
    }

    [Fact]
    public async Task Запаркована_задача_чекає_звільнення_і_будиться_ним()
    {
        var documentId = -Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var woke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DocumentRecalcWaiters.Park(
            documentId, DocumentRecalcWaiters.Generation(documentId), () => { woke.TrySetResult(); return Task.FromResult(true); });

        Assert.Equal(1, DocumentRecalcWaiters.ParkedCount(documentId));
        Assert.False(woke.Task.IsCompleted);

        DocumentRecalcWaiters.Release(documentId);
        await woke.Task.WaitAsync(Patience);
        Assert.Equal(0, DocumentRecalcWaiters.ParkedCount(documentId));
    }

    /// <summary>⛔ L-огляд #1307 (LOW): таблиця номерів звільнень обмежена; викидання не губить розбудження.</summary>
    [Fact]
    public async Task Таблиця_номерів_звільнень_обмежена_і_викидання_не_губить_розбудження()
    {
        var watched = -Random.Shared.NextInt64(1_000_000, long.MaxValue / 2);
        var seen = DocumentRecalcWaiters.Generation(watched); // задача прочитала номер ДО спроби лока (документа ще не було)

        DocumentRecalcWaiters.Release(watched); // лок звільнили між спробою і паркуванням …
        for (var i = 1; i <= DocumentRecalcWaiters.MaxTracked + 10; i++)
        {
            DocumentRecalcWaiters.Release(watched - i); // … і таблицю викинуло
        }

        Assert.True(DocumentRecalcWaiters.TrackedCount <= DocumentRecalcWaiters.MaxTracked + 1, $"{DocumentRecalcWaiters.TrackedCount} записів");
        var woke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DocumentRecalcWaiters.Park(watched, seen, () => { woke.TrySetResult(); return Task.FromResult(true); });
        await woke.Task.WaitAsync(Patience);
    }

    /// <summary>
    /// Замір на копії (17.12): задача, що чекала в черзі документа раніше поставленої (<see cref="QuartzDocumentFifo"/>),
    /// стартувала через 2 с після неї — розбудження було лише на звільнення лока. Тепер його дає й зняття з черги.
    /// </summary>
    [Fact]
    public async Task Зняття_задачі_з_черги_документа_будить_запарковану_одразу()
    {
        var documentId = Random.Shared.NextInt64(9_000_000_000, 9_900_000_000);
        const string scheduler = "coalesce-fifo-wake";
        var head = JobBuilder.Create<QuartzJobAdapter>()
            .WithIdentity($"fifo-head-{documentId}")
            .UsingJobData(QuartzDocumentFifo.DocumentKey, documentId)
            .UsingJobData(QuartzDocumentFifo.SequenceKey, QuartzDocumentFifo.NextSequence())
            .StoreDurably()
            .Build();
        QuartzDocumentFifo.Scheduled(scheduler, head.Key.Name, QuartzDocumentFifo.Track(scheduler, head));

        var woke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DocumentRecalcWaiters.Park(
            documentId, DocumentRecalcWaiters.Generation(documentId), () => { woke.TrySetResult(); return Task.FromResult(true); });
        Assert.Equal(1, DocumentRecalcWaiters.ParkedCount(documentId));
        Assert.False(woke.Task.IsCompleted);

        QuartzDocumentFifo.Forget(scheduler, head.Key.Name);
        await woke.Task.WaitAsync(Patience);
        Assert.Equal(0, DocumentRecalcWaiters.ParkedCount(documentId));
    }

    // ── Світ ─────────────────────────────────────────────────────────────────────────────────────────────────

    private static object Payload(TestDocument doc)
        => new
        {
            doc.DocumentId,
            doc.TableInstanceId,
            PeriodKey = doc.PeriodKey.Value,
            Cells = new[] { new { RowId = doc.RowIds[0], ColumnDefId = doc.ColumnDefIds[1] } },
        };

    /// <summary>Вхід 30 уже зафіксовано PATCH, обчислене — старе (20); формула — подвоєння входу.</summary>
    private async Task<TestDocument> ArrangeAsync()
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString)
            .BuildAsync(columnCount: 3, rowCount: 1, rowMode: TableRowMode.Dynamic);

        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
            $"({doc.PeriodKey.Value}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 30, 0, 0), " +
            $"({doc.PeriodKey.Value}, {doc.RowIds[0]}, {doc.ColumnDefIds[2]}, {doc.TableDefId}, 20, 1, 0);");

        return doc;
    }

    private Task SetInputAsync(TestDocument doc, decimal value)
        => ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE doc.CellValue SET ValueNumeric = {value} WHERE PeriodKey = {doc.PeriodKey.Value} AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]}"));

    /// <summary>«Чужий прогін» тримає лок документа (лок + позначка — як у справжнього).</summary>
    private async Task<IAsyncDisposable> HoldAsync(TestDocument doc)
    {
        var db = Sql.CreateContext();
        var lease = await RecalculationDocumentLock.AcquireAsync(
            db, doc.DocumentId, TimeSpan.Zero, CancellationToken.None, [doc.PeriodKey.Value]);
        Assert.NotNull(lease);
        return new Held(lease!, db);
    }

    private ServiceProvider Provider(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Sql.CreateContext());
        services.AddSingleton<IClock, SystemClock>();
        register(services);
        return services.BuildServiceProvider();
    }

    private static async Task<(StdSchedulerFactory Factory, IScheduler Quartz)> QuartzAsync(IServiceProvider provider)
    {
        var factory = new StdSchedulerFactory(new System.Collections.Specialized.NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = $"ecr-tests-{Guid.NewGuid():N}",
            ["quartz.threadPool.threadCount"] = "4",
        });
        var quartz = await factory.GetScheduler();
        quartz.JobFactory = new AdapterFactory(provider);
        return (factory, quartz);
    }

    /// <summary>Задача взяла триґер відкладення (лок зайнятий) — далі тест звільняє лок.</summary>
    private static async Task WaitDeferredAsync(IScheduler quartz, string jobId)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var triggers = await quartz.GetTriggersOfJob(new JobKey(jobId));
            if (triggers.Any(t => t.Key.Name.Contains("-deferred-", StringComparison.Ordinal)))
            {
                await Task.Delay(100);
                return;
            }

            Assert.True(clock.Elapsed < Patience, "Задача не відклалась за зайнятим локом.");
            await Task.Delay(20);
        }
    }

    /// <summary>The deferred start of the job; waits for it while the job is trying the lock.</summary>
    private static async Task<ITrigger> DeferredAsync(IScheduler quartz, string jobId)
    {
        for (var until = DateTime.UtcNow + Patience; ; await Task.Delay(20))
        {
            var deferred = (await quartz.GetTriggersOfJob(new JobKey(jobId)))
                .Where(t => t.Key.Name.Contains("-deferred-", StringComparison.Ordinal)).ToList();
            if (deferred.Count == 1)
            {
                return deferred[0];
            }

            Assert.True(DateTime.UtcNow < until, $"{jobId}: {deferred.Count} deferred starts, expected one.");
        }
    }

    /// <summary>
    /// The deferred start is moved an hour away, so that only the release of the lock can start the job in this test. (Before, a start
    /// within two seconds was the proof, and a busy machine was slower than that.) The key stays: the release finds the trigger by it.
    /// </summary>
    private static async Task OnlyTheReleaseCanStartItAsync(IScheduler quartz, string jobId)
    {
        ITrigger deferred;
        do
        {
            deferred = await DeferredAsync(quartz, jobId);
        }
        while (await quartz.RescheduleJob(
                   deferred.Key, deferred.GetTriggerBuilder().StartAt(DateTimeOffset.UtcNow.AddHours(1)).Build()) is null);
    }

    /// <summary>No trigger waits and nothing executes: every run there was going to be has been counted.</summary>
    private static async Task NothingLeftToRunAsync(IScheduler quartz)
    {
        for (var until = DateTime.UtcNow + Patience; ; await Task.Delay(20))
        {
            var waiting = await quartz.GetTriggerKeys(GroupMatcher<TriggerKey>.AnyGroup());
            if (waiting.Count == 0 && (await quartz.GetCurrentlyExecutingJobs()).Count == 0)
            {
                return;
            }

            Assert.True(DateTime.UtcNow < until, "Still waiting to run: " + string.Join(", ", waiting));
        }
    }

    private async Task WaitOutputAsync(TestDocument doc, decimal expected, Stopwatch since)
    {
        while (await OutputAsync(doc) != expected)
        {
            Assert.True(since.Elapsed < Patience, $"Обчислене не стало {expected}.");
            await Task.Delay(20);
        }
    }

    private async Task<decimal?> OutputAsync(TestDocument doc)
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = string.Create(
            CultureInfo.InvariantCulture,
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[2]}");
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? null : (decimal)result;
    }

    private async Task<IReadOnlyList<(int PeriodKey, long Revision)>> MarksAsync(long documentId)
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = string.Create(
            CultureInfo.InvariantCulture,
            $"SELECT PeriodKey, Revision FROM itg.DocumentRecalcMark WHERE DocumentId = {documentId} ORDER BY PeriodKey");
        var rows = new List<(int, long)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetInt32(0), reader.GetInt64(1)));
        }

        return rows;
    }

    private Task OrphanMarkAsync(long documentId, int period)
        => ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"INSERT INTO itg.DocumentRecalcMark (DocumentId, PeriodKey, Revision, MarkedAt) VALUES ({documentId}, {period}, 3, DATEADD(minute, -10, SYSUTCDATETIME()));"));

    private ServiceProvider SweeperScope(ICalculationTrigger trigger)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Sql.CreateContext());
        services.AddSingleton(trigger);
        return services.BuildServiceProvider();
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Held(IAsyncDisposable lease, EcrDbContext db) : IAsyncDisposable
    {
        private int disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }

            await lease.DisposeAsync();
            await db.DisposeAsync();
        }
    }

    private sealed class AdapterFactory(IServiceProvider provider) : IJobFactory
    {
        public IJob NewJob(TriggerFiredBundle bundle, IScheduler scheduler)
            => new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance);

        public void ReturnJob(IJob job)
        {
        }
    }
}

/// <summary>Лічильник прогонів, що справді рахували (взяли лок і завершились).</summary>
public sealed class RunCounter
{
    private int completed;

    public int Completed => Volatile.Read(ref completed);

    public TaskCompletionSource FirstRun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Started() => FirstRun.TrySetResult();

    public void Done() => Interlocked.Increment(ref completed);
}

/// <summary>Справжня задача формул + лічильник завершених прогонів.</summary>
public sealed class CountingFormulaJob(FormulaRecalculationJob inner, RunCounter counter) : IFormulaRecalculationJob
{
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        await inner.ExecuteAsync(payload, progress, ct);
        counter.Started();
        counter.Done();
    }
}

/// <summary>Перерахунок документа, зведений до суті для черги: лок документа за періодом payload і короткий прогін.</summary>
public sealed class LockingRecalculationJob(EcrDbContext db, RunCounter counter) : IRecalculationJob
{
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(payload as string ?? JsonSerializer.Serialize(payload));
        var documentId = Field(json.RootElement, "documentId").GetInt64();
        var periodKey = Field(json.RootElement, "periodKey").GetInt32();

        await using var lease = await RecalculationDocumentLock.AcquireAsync(
            db, documentId, RecalculationDocumentLock.BusyWait, ct, [periodKey]);
        counter.Started();
        await Task.Delay(50, ct);
        counter.Done();
    }

    private static JsonElement Field(JsonElement root, string name)
        => root.EnumerateObject().First(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;
}
