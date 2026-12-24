// tests/Ecr.Infrastructure.Tests/Jobs/FormulaRecalculationDocumentPassSqlTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// L2 (recalc-latency), наскрізно на справжньому SQL: ОДНА задача формул на документ обходить усі зачеплені
/// періоди за зростанням під ОДНИМ локом; результат збігається з послідовною обробкою по періодах.
/// </summary>
/// <remarks>
/// ⛔ Мутації: (1) у циклі проходу брати не найменший, а найбільший період — червоний «за зростанням»;
/// (2) у <c>FormulaRecalculationJob</c> не зливати читачів у перелік (<c>next.AddSource</c> пропустити) — червоні
/// «еквівалентність» і «жоден період не втрачено»; (3) <c>Hops</c> читача не збільшувати (<c>item.Hops + 1</c> → 0) —
/// «цикл» виходить на <c>MaxPasses</c>, а не на стелю ланцюжка; (4) брати лок у кожному періоді — червоний «лок раз».
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class FormulaRecalculationDocumentPassSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
    private const int ShiftFormulaId = 920_411;
    private const int SumFormulaId = 920_412;
    private const decimal StaleOutput = -1m;
    private static readonly int[] Months = [3, 4, 5, 6, 7];

    /// <summary>Накопичувальна сума: вихід періоду = вихід попереднього + власний вхід.</summary>
    private const string Chain = "SUM([Period:-1].[C])";

    /// <summary>Двосторонній цикл між сусідніми періодами: розбіжний, якщо його не обрізати.</summary>
    private const string Cycle = "SUM([Period:-1].[C]) + SUM([Period:+1].[C])";

    // ── еквівалентність ──────────────────────────────────────────────────────

    /// <summary>
    /// Диференційний доказ: один прохід по насінню з різних періодів дає ті самі значення, що (а) окремі задачі по
    /// періоду в довільному порядку («як було») і (б) повний перерахунок року за зростанням — еталон фіксованої точки.
    /// </summary>
    [Fact]
    public async Task Один_прохід_дає_ті_самі_значення_що_окремі_задачі_по_періодах_і_повний_перерахунок()
    {
        var single = await ArrangeAsync(Chain);
        var perPeriod = await ArrangeAsync(Chain);
        var full = await ArrangeAsync(Chain);
        foreach (var world in new[] { single, perPeriod, full })
        {
            await SetInputAsync(world, 3, 100m);
            await SetInputAsync(world, 5, 500m);
        }

        // Нове: одна задача, насіння трьох періодів у «неправильному» порядку.
        var audit = new RecordingAuditWriter();
        var progress = await RunJobAsync(
            single,
            new FormulaRecalculationRequest(
                single.Instance(7).InstanceId, Period(7),
                [Seed(single, 7), Seed(single, 3), Seed(single, 5)], single.Doc.DocumentId),
            audit);

        // Як було: по задачі на період, у порядку НАДХОДЖЕННЯ (спадному), кожна окремо.
        foreach (var month in new[] { 5, 3 })
        {
            await RunJobAsync(
                perPeriod,
                new FormulaRecalculationRequest(
                    perPeriod.Instance(month).InstanceId, Period(month), [Seed(perPeriod, month)],
                    perPeriod.Doc.DocumentId),
                new RecordingAuditWriter());
        }

        // Еталон: повний перерахунок за зростанням (кожен період читає вже готовий попередній).
        await using (var db = full.Builder.CreateContext())
        {
            foreach (var month in Months)
            {
                await Formulas(db, full, new RecordingAuditWriter())
                    .RecalculateAllAsync(full.Doc.DocumentId, new PeriodKey(Period(month)), CancellationToken.None);
            }
        }

        foreach (var month in Months)
        {
            var expected = await OutputAsync(full, month);
            Assert.NotEqual(StaleOutput, expected);
            Assert.Equal(expected, await OutputAsync(single, month));
            Assert.Equal(expected, await OutputAsync(perPeriod, month));
        }

        // Лічильники: кожен період написано рівно раз, за зростанням; підсумок = кількість змінених комірок.
        Assert.Equal([Period(3), Period(4), Period(5), Period(6), Period(7)], audit.PeriodsInOrder);
        // B і C кожного з п'яти періодів — по одній зміні, ніяких повторних записів.
        Assert.Equal(Months.Length * 2, progress.Written);
        Assert.Equal([Period(3), Period(4), Period(5), Period(6), Period(7)], progress.Periods);
    }

    [Fact]
    public async Task Читачі_дораховуються_тим_самим_проходом_кожен_раз_і_жоден_період_не_втрачено()
    {
        // Без вхідного значення в 7-му: правка лише періоду 6 і 4 (насіння) — 5 і 7 читачі через ланцюжок.
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 4, 45m);
        await SetInputAsync(world, 6, 65m);

        var audit = new RecordingAuditWriter();
        var progress = await RunJobAsync(
            world,
            new FormulaRecalculationRequest(
                world.Instance(6).InstanceId, Period(6), [Seed(world, 6), Seed(world, 4)], world.Doc.DocumentId),
            audit);

        // 4, 5 (читач), 6, 7 (читач) — кожен рівно раз, за зростанням; 3 не зачеплено (читає ніхто з правлених).
        Assert.Equal([Period(4), Period(5), Period(6), Period(7)], audit.PeriodsInOrder);
        Assert.Equal(30m, await OutputAsync(world, 3)); // не зачеплено: лишилось базовим
        Assert.Equal(Period(4), progress.Periods[0]);
        Assert.Equal(Period(7), progress.Periods[^1]);
    }

    // ── лок ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task П_ять_періодів_одне_взяття_лока_документа()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 3, 100m);

        var acquisitions = new List<long>();
        RecalculationDocumentLock.AcquireObserver.Value = acquisitions.Add;
        try
        {
            var progress = await RunJobAsync(
                world,
                new FormulaRecalculationRequest(
                    world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId),
                new RecordingAuditWriter());

            Assert.Equal(Months.Length, progress.Periods.Count);
        }
        finally
        {
            RecalculationDocumentLock.AcquireObserver.Value = null;
        }

        Assert.Equal([world.Doc.DocumentId], acquisitions);
    }

    // ── відкладення (D-8) ────────────────────────────────────────────────────

    /// <summary>
    /// ⛔ D-8: період-читач 4, знайдений у прогоні (C березня змінилась), відкладено (його аркуш подається). Повтор
    /// виконує ПОЧАТКОВИЙ payload — лише насіння березня, де вже все записано, — тож читач квітня мусить піти окремою
    /// постановкою з уже знайденим джерелом. Мутація: прибрати <c>RequeueSourcesAsync</c> перед <c>throw deferral</c> —
    /// постановки немає, квітень лишається застарілим (червоне).
    /// </summary>
    [Fact]
    [Trait("Finding", "D-8")]
    public async Task Відкладений_період_читач_ставиться_окремо_зі_знайденими_джерелами()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 3, 100m);
        var request = new FormulaRecalculationRequest(
            world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId);

        var busy = true;
        var jobs = Substitute.For<IBackgroundJobScheduler>();

        // Аркуш квітня подається: стан періоду-читача під час прогону кидає ту саму відмову, що SheetEditGate.
        var periods = Periods(world);
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Period(4), Arg.Any<CancellationToken>())
            .Returns(_ => busy
                ? Task.FromException<PeriodState?>(new Ecr.Application.Errors.ConcurrencyConflictException(
                    "ECR-DOC-4091", "busy",
                    new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-4091.sheetBeingSubmitted" }))
                : Task.FromResult<PeriodState?>(PeriodState.Open));

        await using (var db = world.Builder.CreateContext())
        {
            var job = Job(db, world, jobs, periods);
            await Assert.ThrowsAsync<JobDeferredException>(
                () => job.ExecuteAsync(request, new CapturingJobProgress(), CancellationToken.None));
        }

        var april = Assert.Single(
                jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .GetArguments()[1]!;
        Assert.Contains($"\"PeriodKey\":{Period(4)}", System.Text.Json.JsonSerializer.Serialize(april), StringComparison.Ordinal);

        // Подання завершилось: виконавець повторює початкову задачу і виконує нову постановку.
        busy = false;
        foreach (var payload in new object[] { request, april })
        {
            await using var db = world.Builder.CreateContext();
            await Job(db, world, Substitute.For<IBackgroundJobScheduler>(), periods)
                .ExecuteAsync(payload, new CapturingJobProgress(), CancellationToken.None);
        }

        // Еталон: вихід квітня = вихід березня + власний вхід квітня (40).
        Assert.Equal(await OutputAsync(world, 3) + 40m, await OutputAsync(world, 4));
    }

    /// <summary>
    /// ⛔ D-8 (непередбачений виняток): прохід березня змінив C, читач квітня знайдений, але обробка квітня падає
    /// не «зайнятістю», а довільним винятком. Ретрай виконав би ПОЧАТКОВИЙ payload (лише насіння березня) і читача не знайшов —
    /// тож квітень ставиться окремою постановкою, а виняток іде далі. Мутація: прибрати catch-all навколо проходу — постановки
    /// немає (червоне). Скасування не ловиться: постановки немає й тоді.
    /// </summary>
    [Theory]
    [Trait("Finding", "D-8")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Непередбачений_виняток_посеред_проходу_ставить_читача_окремо_а_скасування_ні(bool cancellation)
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 3, 100m);
        var request = new FormulaRecalculationRequest(
            world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId);

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var periods = Periods(world);
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Period(4), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PeriodState?>(
                cancellation ? new OperationCanceledException() : new InvalidOperationException("boom")));

        await using (var db = world.Builder.CreateContext())
        {
            var job = Job(db, world, jobs, periods);
            if (cancellation)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(
                    () => job.ExecuteAsync(request, new CapturingJobProgress(), CancellationToken.None));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => job.ExecuteAsync(request, new CapturingJobProgress(), CancellationToken.None));
            }
        }

        var enqueued = jobs.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync)).ToList();
        if (cancellation)
        {
            Assert.Empty(enqueued);
            return;
        }

        var april = Assert.Single(enqueued).GetArguments()[1]!;
        Assert.Contains($"\"PeriodKey\":{Period(4)}", System.Text.Json.JsonSerializer.Serialize(april), StringComparison.Ordinal);
    }

    /// <summary>
    /// fx-source-state-misses-computed-cell (2): March (the edit) and April (its reader) are committed, May fails. The retry carries
    /// only the edit of March and finds April unchanged. The dependents of the source must still hear about April - from the failed
    /// pass or from the retry - and also when the pass is cancelled and never repeated.
    /// </summary>
    [Theory]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Months_committed_before_a_failure_reach_the_dependents(bool cancelledForGood)
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 3, 100m);
        var request = new FormulaRecalculationRequest(
            world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId);
        var before = await OutputAsync(world, 4);

        var told = new HashSet<int>();
        var hook = Substitute.For<IRecalculationCompletionHook>();
        hook.OnCellsEditedAsync(
                Arg.Do<IReadOnlyDictionary<long, int[]>>(s => told.UnionWith(s[world.Doc.DocumentId])), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        hook.OnSucceededAsync(
                Arg.Do<IReadOnlyDictionary<long, int[]>>(s => told.UnionWith(s[world.Doc.DocumentId])), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var periods = Periods(world);
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Period(5), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PeriodState?>(
                cancelledForGood ? new OperationCanceledException() : new InvalidOperationException("boom")));
        await using (var db = world.Builder.CreateContext())
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Job(db, world, Substitute.For<IBackgroundJobScheduler>(), periods, hook)
                .ExecuteAsync(request, new CapturingJobProgress(), CancellationToken.None));
        }

        Assert.NotEqual(before, await OutputAsync(world, 4)); // April really was written by the failed pass
        if (!cancelledForGood)
        {
            await using var db = world.Builder.CreateContext();
            await Job(db, world, Substitute.For<IBackgroundJobScheduler>(), Periods(world), hook)
                .ExecuteAsync(request, new CapturingJobProgress(), CancellationToken.None);
        }

        Assert.Contains(Period(4), told);
    }

    /// <summary>
    /// ⛔ D-8: «отруйний» період-читач падає детерміновано. Кожна перепостановка несе Hops + 1, тож ланцюжок задач
    /// обривається на <c>MaxHops</c> (а не ставить себе без кінця). Мутація: перепоставляти з тими самими Hops — цикл не
    /// завершується, ліміт ітерацій тесту спрацьовує (червоне).
    /// </summary>
    [Fact]
    [Trait("Finding", "D-8")]
    public async Task Отруйний_читач_не_перепоставляється_без_кінця()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 3, 100m);
        object payload = new FormulaRecalculationRequest(
            world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId);

        var periods = Periods(world);
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Period(4), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PeriodState?>(new InvalidOperationException("boom")));

        var runs = 0;
        while (runs < Ecr.Infrastructure.Jobs.CrossPeriodFanOut.MaxHops + 5)
        {
            runs++;
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            await using (var db = world.Builder.CreateContext())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => Job(db, world, jobs, periods).ExecuteAsync(payload, new CapturingJobProgress(), CancellationToken.None));
            }

            var next = jobs.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync)).ToList();
            if (next.Count == 0)
            {
                break;
            }

            payload = next[0].GetArguments()[1]!;
        }

        Assert.True(runs <= Ecr.Infrastructure.Jobs.CrossPeriodFanOut.MaxHops + 2, $"Ланцюжок не обірвався: {runs} запусків.");
    }

    /// <summary>
    /// April is being submitted, so the pass is postponed after March is committed. The dependents hear about March at once: the next
    /// attempt may never come.
    /// </summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task A_postponed_pass_tells_the_dependents_about_the_months_it_has_written()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 3, 100m);
        var request = new FormulaRecalculationRequest(
            world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId);
        var told = new List<int[]>();
        var hook = Substitute.For<IRecalculationCompletionHook>();
        hook.OnCellsEditedAsync(
                Arg.Do<IReadOnlyDictionary<long, int[]>>(s => told.Add(s[world.Doc.DocumentId])), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var periods = Periods(world);
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Period(4), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PeriodState?>(new Ecr.Application.Errors.ConcurrencyConflictException(
                "ECR-DOC-4091", "busy",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-4091.sheetBeingSubmitted" })));

        await using (var db = world.Builder.CreateContext())
        {
            await Assert.ThrowsAsync<JobDeferredException>(() => Job(db, world, Substitute.For<IBackgroundJobScheduler>(), periods, hook)
                .ExecuteAsync(request, new CapturingJobProgress(), CancellationToken.None));
        }

        Assert.Equal([Period(3)], Assert.Single(told)); // not April: it was not written
    }

    /// <summary>The dependents could not be queued: the job succeeds, its numbers are written, and its summary says what to do.</summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task A_job_whose_dependents_could_not_be_queued_succeeds_and_says_so()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 3, 100m);
        var before = await OutputAsync(world, 3);
        var hook = Substitute.For<IRecalculationCompletionHook>();
        hook.QueueingFailed.Returns(true);
        var progress = new CapturingJobProgress();

        await using (var db = world.Builder.CreateContext())
        {
            await Job(db, world, Substitute.For<IBackgroundJobScheduler>(), Periods(world), hook).ExecuteAsync(
                new FormulaRecalculationRequest(world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId),
                progress, CancellationToken.None);
        }

        Assert.NotEqual(before, await OutputAsync(world, 3));
        Assert.True(JobProgressMessageCodec.TryDecode(progress.Last, out var summary));
        Assert.Equal("jobs.dependentsNotQueuedMore", summary.Key); // in front of the summary of its own
        Assert.NotEmpty(summary.Params!["document"]);
        Assert.True(progress.Written > 0); // what it wrote, and where, stays readable for the open page
        Assert.Contains(Period(3), progress.Periods);
    }

    /// <summary>
    /// A cancelled job (a service that stops) tells the dependents once more, but does not wait for a database that does not answer.
    /// </summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task A_cancelled_job_does_not_wait_for_a_queue_that_does_not_answer()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 3, 100m);
        var hook = Substitute.For<IRecalculationCompletionHook>();
        hook.OnCellsEditedAsync(Arg.Any<IReadOnlyDictionary<long, int[]>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>()));
        var periods = Periods(world);
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Period(4), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PeriodState?>(new OperationCanceledException("the job was cancelled")));

        await using var db = world.Builder.CreateContext();
        var error = await Record.ExceptionAsync(() => Job(db, world, Substitute.For<IBackgroundJobScheduler>(), periods, hook)
            .ExecuteAsync(
                new FormulaRecalculationRequest(world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId),
                new CapturingJobProgress(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal("the job was cancelled", error.Message);
        await hook.ReceivedWithAnyArgs(1).OnCellsEditedAsync(default!, default);
    }

    /// <summary>
    /// The write of formula numbers raises the version of the table instance of each month where a number changed, and of no other;
    /// the rows keep theirs. The same recalculation once more writes nothing and raises nothing.
    /// </summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task A_changed_formula_number_raises_the_version_of_its_table_instance_only()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 6, 100m);
        var request = new FormulaRecalculationRequest(
            world.Instance(6).InstanceId, Period(6), [Seed(world, 6)], world.Doc.DocumentId);
        var (instances, rows) = await VersionsAsync(world);

        await RunJobAsync(world, request, new RecordingAuditWriter());
        var (after, rowsAfter) = await VersionsAsync(world);
        await RunJobAsync(world, request, new RecordingAuditWriter());
        var (again, _) = await VersionsAsync(world);

        Assert.Equal([Period(6), Period(7)], after.Where(v => v.Value != instances[v.Key]).Select(v => v.Key).Order());
        Assert.Equal(rows, rowsAfter);
        Assert.Equal(after, again);
    }

    private async Task<(Dictionary<int, long> Instances, Dictionary<int, long> Rows)> VersionsAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var instances = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == world.Doc.DocumentId)
            .Select(i => new { i.Id, i.PeriodKeyValue, i.RowVersion })
            .ToListAsync();
        var ids = instances.Select(i => i.Id).ToList();
        var rows = await db.TableRows.AsNoTracking()
            .Where(r => ids.Contains(r.TableInstanceId))
            .Select(r => new { r.PeriodKeyValue, r.RowVersion })
            .ToListAsync();
        static long Number(byte[] version) => System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(version);
        return (instances.GroupBy(i => i.PeriodKeyValue).ToDictionary(g => g.Key, g => g.Sum(i => Number(i.RowVersion))),
            rows.GroupBy(r => r.PeriodKeyValue).ToDictionary(g => g.Key, g => g.Sum(r => Number(r.RowVersion))));
    }

    private FormulaRecalculationJob Job(
        EcrDbContext db, World world, IBackgroundJobScheduler jobs, IPeriodStore periods, IRecalculationCompletionHook? hook = null,
        ReaderMonthMarks? marks = null)
    {
        var bulk = new BulkCellLoader(sql.ConnectionString, 1000);
        // Віяло бачить звичайні стани періодів (подається лише АРКУШ квітня, період не закрито): «зайнятість» кидає тільки
        // перевірка стану періоду-читача в самій задачі.
        var fanOut = new CrossPeriodFanOut(
            new RowStore(db, bulk, new TestClock(Now)), Versions(world), Periods(world), jobs, db);

        return new FormulaRecalculationJob(
            Formulas(db, world, new RecordingAuditWriter(), marks), db, fanOut, periods, completionHook: hook, readerMonths: marks);
    }

    // ── завершення ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Циклічні_міжперіодні_посилання_обриваються_стелею_ланцюжка_а_не_безкінечністю()
    {
        var world = await ArrangeAsync(Cycle);

        // Старт: «у періоді 4 змінилась колонка OUT» — період-читач 5 (старий формат задачі читача).
        var audit = new RecordingAuditWriter();
        var progress = await RunJobAsync(
            world,
            new FormulaRecalculationRequest(
                0, Period(5),
                [new DirtyCell(0, world.Doc.ColumnDefIds[3], world.Doc.TableDefId, 4, 0)],
                world.Doc.DocumentId),
            audit);

        // Задача завершилась (інакше тест завис би), робила не один прохід, і зупинила її саме стеля ланцюжка:
        // до `MaxPasses` не дійшло.
        Assert.True(audit.Calls > 2, $"Прохід має піти по ланцюжку читачів, а було {audit.Calls}.");
        Assert.True(
            audit.Calls < FormulaRecalculationJob.MaxPasses,
            $"Обрив мав статися стелею ланцюжка (hops), а не страховкою MaxPasses: {audit.Calls} проходів.");
        Assert.True(progress.Written > 0);
    }

    // ── світ ─────────────────────────────────────────────────────────────────

    private static int Period(int month) => 202600 + month;

    private static DirtyCell Seed(World world, int month)
        => new(
            world.Instance(month).RowId, world.Doc.ColumnDefIds[1],
            PeriodKey: Period(month), TableInstanceId: world.Instance(month).InstanceId);

    private async Task<World> ArrangeAsync(string expression, bool baseline = true)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202603, columnCount: 4, rowCount: 1, rowMode: TableRowMode.Dynamic);
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instances = new Dictionary<int, (long InstanceId, long RowId)>
        {
            [3] = (doc.TableInstanceId, doc.RowIds[0]),
        };

        await using (var setup = builder.CreateContext())
        {
            var rowKey = (await setup.TableRows.SingleAsync(
                r => r.Id == doc.RowIds[0] && r.PeriodKeyValue == 202603)).RowKeyValue;

            var march = await setup.Periods.SingleAsync(
                p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == 202603);
            march.AdvanceTo(PeriodState.Open, DateTime.UtcNow);

            foreach (var month in Months.Where(m => m != 3))
            {
                var key = new PeriodKey(Period(month));
                var entity = new Period(
                    doc.ProjectId, key, (byte)key.Sequence,
                    new DateOnly(key.Year, key.Sequence, 1), new DateOnly(key.Year, key.Sequence, 28));
                entity.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
                setup.Periods.Add(entity);

                var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
                var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
                setup.TableInstances.Add(new TableInstance(key, instanceId, doc.DocumentId, doc.TableDefId, Now));
                setup.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create(rowKey), 1, Now));
                await setup.SaveChangesAsync();
                instances[month] = (instanceId, rowId);
            }

            await setup.SaveChangesAsync();
        }

        // Вхід IN = місяць × 10; B і C (обчислювані) — застарілі (-1) у кожному періоді.
        foreach (var (month, (_, rowId)) in instances)
        {
            await ExecuteAsync(
                "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
                $"({Period(month)}, {rowId}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, {month * 10}, 0, 0), " +
                $"({Period(month)}, {rowId}, {doc.ColumnDefIds[2]}, {doc.TableDefId}, {StaleOutput.ToString(CultureInfo.InvariantCulture)}, 1, 0), " +
                $"({Period(month)}, {rowId}, {doc.ColumnDefIds[3]}, {doc.TableDefId}, {StaleOutput.ToString(CultureInfo.InvariantCulture)}, 1, 0);");
        }

        var world = new World(builder, doc, instances, expression);
        if (baseline)
        {
            // Узгоджений початковий стан: повний перерахунок року за зростанням (інакше застарілі B/C різних
            // періодів змішалися б із результатом перевірюваного шляху).
            await using var db = builder.CreateContext();
            foreach (var month in Months)
            {
                await Formulas(db, world, new RecordingAuditWriter())
                    .RecalculateAllAsync(doc.DocumentId, new PeriodKey(Period(month)), CancellationToken.None);
            }
        }

        return world;
    }

    private Task SetInputAsync(World world, int month, decimal value)
        => ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = {value.ToString(CultureInfo.InvariantCulture)} " +
            $"WHERE PeriodKey = {Period(month)} AND TableRowId = {world.Instance(month).RowId} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[1]}");

    /// <summary>
    /// B179 L2 (Q1) ✎ L2b: успішний прохід задачі формул з НАСІННЯМ (правка комірки) кличе хук як «правку комірок» —
    /// з документом, періодами насіння й записаними читачами; шлях «перерахунок завершено» (батьківська одразу) — ні.
    /// </summary>
    /// <remarks>
    /// Мутація: у <c>FormulaRecalculationJob</c> кликати завжди <c>OnSucceededAsync</c> (як у L2) — червоний.
    /// ✎ L2b: переписано з <c>B179_успішний_прохід_кличе_хук_джерела_з_періодами_насіння_й_читачів</c> (той чекав
    /// <c>OnSucceededAsync</c>, ланка 0); пара без насіння — <c>B179_прохід_лише_з_міжперіодних_джерел_кличе_хук_як_у_L2</c>.
    /// </remarks>
    [Fact]
    [Trait("Directive", "B179")]
    public async Task B179_прохід_правки_кличе_хук_правки_комірок_з_періодами_насіння_й_читачів()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 4, 45m);

        var hook = Substitute.For<IRecalculationCompletionHook>();
        IReadOnlyDictionary<long, int[]>? seen = null;
        hook.OnCellsEditedAsync(Arg.Do<IReadOnlyDictionary<long, int[]>>(s => seen = s), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await RunJobAsync(
            world,
            new FormulaRecalculationRequest(world.Instance(4).InstanceId, Period(4), [Seed(world, 4)], world.Doc.DocumentId),
            new RecordingAuditWriter(),
            hook);

        await hook.ReceivedWithAnyArgs(1).OnCellsEditedAsync(default!, default);
        await hook.DidNotReceiveWithAnyArgs().OnSucceededAsync(default!, default, default);
        Assert.NotNull(seen);
        Assert.Equal([Period(4), Period(5), Period(6), Period(7)], seen[world.Doc.DocumentId]);
    }

    /// <summary>integ-recalc-queue: the hook learns whether the edit was a person's (marker of the edit), not a system write.</summary>
    /// <remarks>MUTATION: <c>PersonEdit</c> is not passed, or is always true - red.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Edit_hook_knows_whether_a_person_made_the_edit(bool person)
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 4, 47m);
        var hook = Substitute.For<IRecalculationCompletionHook>();
        IReadOnlyDictionary<long, int[]>? seen = null;
        hook.OnCellsEditedAsync(Arg.Do<IReadOnlyDictionary<long, int[]>>(s => seen = s), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        DirtyCell[] cells = person
            ? [Seed(world, 4), new DirtyCell(0, 0, PeriodKey: Period(4), TableInstanceId: world.Instance(4).InstanceId, HumanEdit: true)]
            : [Seed(world, 4)];

        await RunJobAsync(
            world, new FormulaRecalculationRequest(world.Instance(4).InstanceId, Period(4), cells, world.Doc.DocumentId),
            new RecordingAuditWriter(), hook);

        Assert.Equal(person, Assert.IsType<ChangedPeriodsDictionary>(seen).PersonEdit);
    }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): хук правки отримує колонки, змінені в кожному періоді проходу (насіння й похідні) — з них
    /// хук джерела виводить місяці правки річного/квартального документа-джерела.
    /// </summary>
    /// <remarks>Мутація: не передавати <c>ChangedColumns</c> у <c>ChangedPeriodsDictionary</c> — червоний.</remarks>
    [Fact]
    [Trait("Finding", "PERF-06")]
    public async Task PERF06b_хук_правки_отримує_змінені_колонки_за_періодом()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 4, 46m);

        var hook = Substitute.For<IRecalculationCompletionHook>();
        IReadOnlyDictionary<long, int[]>? seen = null;
        hook.OnCellsEditedAsync(Arg.Do<IReadOnlyDictionary<long, int[]>>(s => seen = s), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await RunJobAsync(
            world,
            new FormulaRecalculationRequest(world.Instance(4).InstanceId, Period(4), [Seed(world, 4)], world.Doc.DocumentId),
            new RecordingAuditWriter(),
            hook);

        var columns = Assert.IsType<ChangedPeriodsDictionary>(seen).ChangedColumns;
        Assert.NotNull(columns);
        Assert.Contains(world.Doc.ColumnDefIds[1], columns[Period(4)]);
        Assert.Contains(world.Doc.ColumnDefIds[3], columns[Period(4)]);
        Assert.Contains(world.Doc.ColumnDefIds[2], columns[Period(5)]);
    }

    /// <summary>
    /// B179 L2b, запобіжник петлі: прохід ЛИШЕ з міжперіодних джерел (його ставить <c>CrossPeriodFanOut</c>, зокрема сам
    /// <c>RecalculationJob</c>) — не правка: хук як у L2 (<c>OnSucceededAsync</c>, ланка 0), власного перерахунку не просить.
    /// </summary>
    /// <remarks>Мутація: у <c>FormulaRecalculationJob</c> кликати завжди <c>OnCellsEditedAsync</c> — червоний.</remarks>
    [Fact]
    [Trait("Directive", "B179")]
    public async Task B179_прохід_лише_з_міжперіодних_джерел_кличе_хук_як_у_L2()
    {
        var world = await ArrangeAsync(Chain);

        // Похідна C періоду 4 змінилась (як після повного перерахунку) — читач 5 рахується від неї.
        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 777 WHERE PeriodKey = {Period(4)} " +
            $"AND TableRowId = {world.Instance(4).RowId} AND ColumnDefId = {world.Doc.ColumnDefIds[3]}");

        var hook = Substitute.For<IRecalculationCompletionHook>();
        var hop = -1;
        hook.OnSucceededAsync(Arg.Any<IReadOnlyDictionary<long, int[]>>(), Arg.Do<int>(h => hop = h), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await RunJobAsync(
            world,
            new FormulaRecalculationRequest(
                0, Period(5), [new DirtyCell(0, world.Doc.ColumnDefIds[3], world.Doc.TableDefId, 4, 0)], world.Doc.DocumentId),
            new RecordingAuditWriter(),
            hook);

        await hook.ReceivedWithAnyArgs(1).OnSucceededAsync(default!, default, default);
        await hook.DidNotReceiveWithAnyArgs().OnCellsEditedAsync(default!, default);
        Assert.Equal(0, hop);
    }

    /// <summary>
    /// ✎ D-577 (Q2), огляд «тестові прогалини»: прохід ПРАВКИ документа з методологією ставить автоперерахунок за періоди
    /// правки й записаних читачів; ✎ H1 — крім періодів, де хук джерела вже поставив власний перерахунок (з місяцями правки);
    /// ✎ M5 — період правки погоджувача несе його аркуш (без позначки «після подання»).
    /// </summary>
    /// <remarks>
    /// Мутації (локально): (1) прибрати виклик <c>editRecalculation.OnEditedAsync</c> у <c>FormulaRecalculationJob</c> — червоний
    /// (жодної постановки); (2) не передавати <c>Claimed</c> — червоний (202604 поставлено); (3) не передавати
    /// <c>ApproverSheets</c> — червоний (202605 без аркуша).
    /// </remarks>
    [Fact]
    [Trait("Requirement", "D-577")]
    public async Task D577_прохід_правки_ставить_автоперерахунок_без_періодів_хука_і_з_аркушем_погоджувача()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 4, 47m);
        await SetInputAsync(world, 5, 57m);
        await using (var db = world.Builder.CreateContext())
        {
            var methodology = new Ecr.Domain.Entities.Calculations.Methodology(
                EcrCode.Create($"FA_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
                world.Doc.TableDefId, world.Doc.ColumnDefIds[^1], methodology.Id, "E_CO2", "{}"));
            await db.SaveChangesAsync();
        }

        var hook = Substitute.For<IRecalculationCompletionHook, IOwnRecalculationClaims>();
        hook.OnCellsEditedAsync(Arg.Any<IReadOnlyDictionary<long, int[]>>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        ((IOwnRecalculationClaims)hook).OwnRecalculationQueued(world.Doc.DocumentId).Returns(new HashSet<int> { Period(4) });
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns("auto");
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns("auto");

        // ✎ P-1201-LIMITS: позначка «закритий місяць правив адміністратор» діє лише на свій період (202606), не на читачів (202607).
        trigger.RequestAfterClosedEditAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns("closed");
        var approverSeed = Seed(world, 5) with { ApproverSheetDefId = world.Doc.SheetDefId };
        await RunJobAsync(
            world,
            new FormulaRecalculationRequest(
                world.Instance(4).InstanceId, Period(4),
                [Seed(world, 4), approverSeed, new DirtyCell(0, 0, PeriodKey: Period(5), TableInstanceId: world.Instance(5).InstanceId, HumanEdit: true),
                 new DirtyCell(0, 0, PeriodKey: Period(6), AdminClosed: true)], world.Doc.DocumentId),
            new RecordingAuditWriter(),
            hook,
            db => new EditAutoRecalculation(db, trigger));

        await trigger.DidNotReceive().RequestAfterEditAsync(world.Doc.DocumentId, new PeriodKey(Period(4)), Arg.Any<CancellationToken>());
        await trigger.DidNotReceive().RequestAfterEditAsync(
            world.Doc.DocumentId, new PeriodKey(Period(4)), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>());
        // ✎ P-1204-ISSUES-ONE-SOURCE (AC-3): періоди НАСІННЯ (5 — правка погоджувача, 6 — закритий, правка адміністратора) —
        // постановка «після правки в цей період»: тригер сам вирішує за станом (закритий — лише аркуші правки).
        await trigger.Received(1).RequestAfterEditInPeriodAsync(
            world.Doc.DocumentId, new PeriodKey(Period(5)), Arg.Any<IReadOnlyCollection<int>?>(),
            Arg.Is<IReadOnlyCollection<int>?>(s => s != null && s.Single() == world.Doc.SheetDefId), Arg.Any<CancellationToken>());
        await trigger.DidNotReceive().RequestAfterEditAsync(world.Doc.DocumentId, new PeriodKey(Period(6)), Arg.Any<CancellationToken>());
        await trigger.DidNotReceiveWithAnyArgs().RequestAfterClosedEditAsync(default, default, default, default);
        await trigger.Received(1).RequestAfterEditInPeriodAsync(
            world.Doc.DocumentId, new PeriodKey(Period(6)), Arg.Any<IReadOnlyCollection<int>?>(),
            Arg.Is<IReadOnlyCollection<int>?>(s => s == null), Arg.Any<CancellationToken>());
        await trigger.Received(1).RequestAfterEditAsync(world.Doc.DocumentId, new PeriodKey(Period(7)), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-1): насіння БЕЗ позначки правки людини (системний запис при читанні — матеріалізація
    /// рядків дозволів, SHEETNAME нового рядка при відкритті/експорті закритого місяця) не дає постановки «правку закомічено» — лише
    /// звичайну, яку тригер для закритого місяця відкидає. З позначкою — «після правки в період».
    /// </summary>
    /// <remarks>Мутація (локально): у <c>FormulaRecalculationJob</c> рахувати насіннєвими всі періоди (без <c>humanEditPeriods</c>) — червоний рядок false.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task HIGH1_системне_насіння_без_позначки_людини_не_ставить_перерахунок_правки(bool humanEdit)
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 5, 57m);
        await using (var db = world.Builder.CreateContext())
        {
            var methodology = new Ecr.Domain.Entities.Calculations.Methodology(
                EcrCode.Create($"FH_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
                world.Doc.TableDefId, world.Doc.ColumnDefIds[^1], methodology.Id, "E_CO2", "{}"));
            await db.SaveChangesAsync();
        }

        var trigger = Substitute.For<ICalculationTrigger>();
        DirtyCell[] cells = humanEdit
            ? [Seed(world, 5), new DirtyCell(0, 0, PeriodKey: Period(5), TableInstanceId: world.Instance(5).InstanceId, HumanEdit: true)]
            : [Seed(world, 5)];
        await RunJobAsync(
            world,
            new FormulaRecalculationRequest(world.Instance(5).InstanceId, Period(5), cells, world.Doc.DocumentId),
            new RecordingAuditWriter(),
            Substitute.For<IRecalculationCompletionHook>(),
            db => new EditAutoRecalculation(db, trigger));

        await trigger.Received(humanEdit ? 1 : 0).RequestAfterEditInPeriodAsync(
            world.Doc.DocumentId, new PeriodKey(Period(5)), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<IReadOnlyCollection<int>?>(),
            Arg.Any<CancellationToken>());
        await trigger.Received(humanEdit ? 0 : 1).RequestAfterEditAsync(world.Doc.DocumentId, new PeriodKey(Period(5)), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (огляд 7b): позначка правки людини — на ЕКЗЕМПЛЯР таблиці. Правка адміністратора в одному
    /// екземплярі місяця, злита в ту саму задачу формул із системним насінням (SHEETNAME/дозвіл при читанні) іншого екземпляра, —
    /// колонки іншого екземпляра «правкою» не стають.
    /// </summary>
    /// <remarks>Мутація (локально): у <c>FormulaRecalculationJob</c> рахувати позначку на весь період (без екземпляра) — червоний.</remarks>
    [Fact]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task Review7b_позначка_людини_не_поширюється_на_системне_насіння_іншого_екземпляра()
    {
        var world = await ArrangeAsync(Chain);
        await SetInputAsync(world, 5, 57m);
        await using (var db = world.Builder.CreateContext())
        {
            var methodology = new Ecr.Domain.Entities.Calculations.Methodology(
                EcrCode.Create($"F7_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
                world.Doc.TableDefId, world.Doc.ColumnDefIds[^1], methodology.Id, "E_CO2", "{}"));
            await db.SaveChangesAsync();
        }

        var human = Seed(world, 5);
        const long otherInstance = 0; // «інший» екземпляр (0 — оригінал за замовчуванням), не екземпляр правки людини
        var system = new DirtyCell(world.Instance(5).RowId, world.Doc.ColumnDefIds[0], PeriodKey: Period(5), TableInstanceId: otherInstance);
        // Колонка насіння людини — на аркуші документа; колонка системного насіння — на «іншому» аркуші знімка.
        const int otherSheet = 977_301;
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Snapshot7b(
            (world.Doc.SheetDefId, world.Doc.TableDefId, world.Doc.ColumnDefIds[1]), (otherSheet, 977_302, world.Doc.ColumnDefIds[0])));
        var trigger = Substitute.For<ICalculationTrigger>();
        await RunJobAsync(
            world,
            new FormulaRecalculationRequest(
                world.Instance(5).InstanceId, Period(5),
                [human, new DirtyCell(0, 0, PeriodKey: Period(5), TableInstanceId: world.Instance(5).InstanceId, HumanEdit: true), system],
                world.Doc.DocumentId),
            new RecordingAuditWriter(),
            Substitute.For<IRecalculationCompletionHook>(),
            db => new EditAutoRecalculation(db, trigger, metadata: metadata));

        await trigger.Received(1).RequestAfterEditInPeriodAsync(
            world.Doc.DocumentId, new PeriodKey(Period(5)),
            Arg.Is<IReadOnlyCollection<int>?>(s => s != null && s.Count == 1 && s.Single() == world.Doc.SheetDefId),
            Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>());
    }

    private static Ecr.Domain.Entities.Configuration.TemplateVersionSnapshot Snapshot7b(params (int Sheet, int Table, int Column)[] sheets)
    {
        var defs = new List<Ecr.Domain.Entities.Configuration.SheetDef>();
        var columns = new Dictionary<int, Ecr.Domain.Entities.Configuration.ColumnDef>();
        foreach (var (sheetId, tableId, columnId) in sheets)
        {
            var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "x" });
            var sheet = new Ecr.Domain.Entities.Configuration.SheetDef(1, EcrCode.Create($"S7B{sheetId}"), name, 1);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(sheet, sheetId);
            var table = new Ecr.Domain.Entities.Configuration.TableDef(sheetId, EcrCode.Create($"T7B{tableId}"), name, 1,
                Ecr.Domain.Enums.TableLayoutKind.PerPeriodInstance, Ecr.Domain.Enums.TableRowMode.Fixed);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, tableId);
            var column = new Ecr.Domain.Entities.Configuration.ColumnDef(tableId, EcrCode.Create($"C7B{columnId}"), name, 1, Ecr.Domain.Enums.CellDataType.Decimal);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(column, columnId);
            table.AddColumn(column);
            sheet.AddTable(table);
            defs.Add(sheet);
            columns[columnId] = column;
        }

        return new Ecr.Domain.Entities.Configuration.TemplateVersionSnapshot(
            1, 0, defs, columns, new Dictionary<(int, string), Ecr.Domain.Entities.Configuration.RowDef>());
    }

    private async Task<CapturingJobProgress> RunJobAsync(
        World world, FormulaRecalculationRequest request, RecordingAuditWriter audit,
        IRecalculationCompletionHook? hook = null, Func<EcrDbContext, EditAutoRecalculation>? edit = null)
    {
        await using var db = world.Builder.CreateContext();

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var bulk = new BulkCellLoader(sql.ConnectionString, 1000);
        var periods = Periods(world);
        var fanOut = new CrossPeriodFanOut(
            new RowStore(db, bulk, new TestClock(Now)), Versions(world), periods, jobs, db);

        var job = new FormulaRecalculationJob(
            Formulas(db, world, audit), db, fanOut, periods, completionHook: hook, editRecalculation: edit?.Invoke(db));
        var progress = new CapturingJobProgress();
        await job.ExecuteAsync(request, progress, CancellationToken.None);

        // Жодної нової задачі: читачі йдуть у той самий прохід.
        Assert.Empty(jobs.ReceivedCalls());

        return progress;
    }

    private static IPeriodStore Periods(World world)
    {
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(world.Doc.DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(PeriodState.Open);

        return periods;
    }

    private static ITemplateVersionStore Versions(World world)
    {
        var versions = Substitute.For<ITemplateVersionStore>();
        var table = world.Doc.TableDefId;
        var inColumn = world.Doc.ColumnDefIds[1];
        var shiftColumn = world.Doc.ColumnDefIds[2];
        var sumColumn = world.Doc.ColumnDefIds[3];

        // F1 (колонка B) читає C сусіднього періоду; F2 (колонка C) = B + IN у своєму періоді. Власна колонка формули
        // не читається (це цикл у межах періоду), тому ланцюжок йде через пару B -> C.
        List<FormulaDependency> dependencies =
        [
            FormulaDependency.ForFormula(
                ShiftFormulaId, dependsOnKind: 3, table, rowKey: null, sumColumn, filterJson: null, periodOffset: -1, sortOrder: 0),
            FormulaDependency.ForFormula(
                SumFormulaId, dependsOnKind: 0, table, rowKey: null, shiftColumn, filterJson: null, periodOffset: null, sortOrder: 1),
            FormulaDependency.ForFormula(
                SumFormulaId, dependsOnKind: 0, table, rowKey: null, inColumn, filterJson: null, periodOffset: null, sortOrder: 2),
        ];
        if (world.Expression == Cycle)
        {
            dependencies.Add(FormulaDependency.ForFormula(
                ShiftFormulaId, dependsOnKind: 3, table, rowKey: null, sumColumn, filterJson: null, periodOffset: 1, sortOrder: 3));
        }

        versions.ListFormulaDependenciesAsync(world.Doc.TemplateVersionId, Arg.Any<CancellationToken>())
            .Returns(dependencies);

        return versions;
    }

    private RecalculationService Formulas(EcrDbContext db, World world, RecordingAuditWriter audit, ReaderMonthMarks? marks = null)
    {
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var clock = new TestClock(Now);

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new RecalculationService(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), Periods(world), Metadata(world),
            Versions(world), new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers,
            audit.Bind(new AuditWriter(db, readerMonths: marks)), clock, new UnitOfWork(db), new SheetEditGate(db));
    }

    private static IMetadataCache Metadata(World world)
    {
        var doc = world.Doc;
        var text = ColumnDefFor(doc, 1, "TXT", CellDataType.String);
        var input = ColumnDefFor(doc, 2, "IN", CellDataType.Decimal);
        var shift = ColumnDefFor(doc, 3, "B", CellDataType.Decimal);
        var sum = ColumnDefFor(doc, 4, "C", CellDataType.Decimal);

        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"SH{doc.SheetDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Sheet" }), 1);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(sheet, doc.SheetDefId);
        var table = new TableDef(doc.SheetDefId, EcrCode.Create($"TB{doc.TableDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Table" }), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(table, doc.TableDefId);
        table.AddColumn(text);
        table.AddColumn(input);
        table.AddColumn(shift);
        table.AddColumn(sum);

        var shiftFormula = new FormulaDef(table.Id, FormulaScope.Column, world.Expression, ExpressionDialect.Template);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(shiftFormula, ShiftFormulaId);
        shiftFormula.AssignColumn(shift.Id);
        table.AddFormula(shiftFormula);
        var sumFormula = new FormulaDef(table.Id, FormulaScope.Column, "[B] + [IN]", ExpressionDialect.Template);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(sumFormula, SumFormulaId);
        sumFormula.AssignColumn(sum.Id);
        table.AddFormula(sumFormula);
        sheet.AddTable(table);

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: doc.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef>
            {
                [text.Id] = text,
                [input.Id] = input,
                [shift.Id] = shift,
                [sum.Id] = sum,
            },
            RowsByKey: new Dictionary<(int, string), RowDef>());

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);

        return metadata;
    }

    private static ColumnDef ColumnDefFor(TestDocument doc, int ordinal, string code, CellDataType type)
    {
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create(code),
            new LocalizedText(new Dictionary<string, string> { ["en"] = code }), ordinal, type);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(column, doc.ColumnDefIds[ordinal - 1]);

        return column;
    }

    private async Task<decimal?> OutputAsync(World world, int month)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT cv.ValueNumeric FROM doc.CellValue cv JOIN doc.TableRow r " +
            "ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId " +
            $"WHERE cv.PeriodKey = {Period(month)} AND cv.ColumnDefId = {world.Doc.ColumnDefIds[3]} " +
            $"AND r.TableInstanceId IN (SELECT Id FROM doc.TableInstance WHERE DocumentId = {world.Doc.DocumentId})";
        var result = await command.ExecuteScalarAsync();

        return result is null or DBNull ? null : (decimal)result;
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record World(
        TestDocumentBuilder Builder,
        TestDocument Doc,
        IReadOnlyDictionary<int, (long InstanceId, long RowId)> Instances,
        string Expression)
    {
        public (long InstanceId, long RowId) Instance(int month) => Instances[month];
    }

    /// <summary>Пише в справжній аудит і запам'ятовує, у які періоди (за порядком викликів) ішов запис.</summary>
    private sealed class RecordingAuditWriter : IAuditWriter
    {
        private IAuditWriter? _inner;

        public List<int> PeriodsInOrder { get; } = [];

        public int Calls { get; private set; }

        public RecordingAuditWriter Bind(IAuditWriter inner)
        {
            _inner = inner;

            return this;
        }

        public async Task WriteCellChangesAsync(IReadOnlyList<CellChangeRecord> changes, CancellationToken ct)
        {
            Calls++;
            // Прохід по періоду може писати двома викликами (інкремент і «з інших періодів») — це один прохід.
            foreach (var period in changes.Select(c => c.Address.PeriodKey.Value).Distinct())
            {
                if (PeriodsInOrder.Count == 0 || PeriodsInOrder[^1] != period)
                {
                    PeriodsInOrder.Add(period);
                }
            }

            await _inner!.WriteCellChangesAsync(changes, ct).ConfigureAwait(false);
        }

        public Task WriteStructureChangeAsync(StructureChangeRecord change, CancellationToken ct)
            => _inner!.WriteStructureChangeAsync(change, ct);

        public Task WriteSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct)
            => _inner!.WriteSecurityEventAsync(evt, ct);

        public Task WriteIndependentSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct)
            => _inner!.WriteIndependentSecurityEventAsync(evt, ct);

        public Task WriteSecurityEventsAsync(IReadOnlyList<SecurityEventRecord> events, CancellationToken ct)
            => _inner!.WriteSecurityEventsAsync(events, ct);

        public Task WritePublicationEventAsync(PublicationEventRecord evt, CancellationToken ct)
            => _inner!.WritePublicationEventAsync(evt, ct);
    }
}
