using Ecr.Application;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-3, AC-5, AC-7): потік розрахунку на РЕАЛЬНОМУ SQL Server крізь справжні
/// <see cref="CalcSubjectSyncHandler"/> → <c>CalcSubjectSyncStore</c> → <see cref="RunCalcSubjectHandler"/>: рядки
/// зберігаються ОДИН раз, видно в кількох проєктах, звірка видаляє зниклі події, запобіжник порожнього джерела, збій не рухає
/// водяний знак.
/// </summary>
/// <remarks>
/// Джерело — фейкова вʼюха (<see cref="IExternalTableSource"/> + <see cref="IExternalEventIdSource"/>), у PI тест не ходить;
/// ✎ fx-calc-streams-live-ready (AC-2): ID-звірка читає ті самі рядки (без водяного знаку), що й дельта.
/// Мутаційні докази (локально, не комітити): прибрати запобіжник «джерело порожнє» в <c>SyncPlan.Reconcile</c> — червоніє
/// <see cref="Порожнє_джерело_нічого_не_видаляє"/>; у <c>CalcSubjectSyncStore.CommitSyncAsync</c> не видаляти
/// <c>DeleteKeys</c> — червоніє <see cref="Синк_зберігає_рядки_раз_а_звірка_видаляє_зниклу_подію"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CalcSubjectStreamSqlTests(SqlServerFixture sql)
{
    /// <summary>✎ integ-pi-sync-chunked: синк читає лише до «зараз + доба» — «зараз» після події пільгового вікна (10.01.2027).</summary>
    private static readonly DateTime Now = new(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Синк_зберігає_рядки_раз_а_звірка_видаляє_зниклу_подію()
    {
        var f = await ArrangeAsync();
        f.View.Rows =
        [
            Row("E1", Utc(2026, 3, 5), "North", 10m),
            Row("E2", Utc(2026, 3, 6), "South", 5m),
            Row("E3", Utc(2027, 1, 10), "North", 1m), // у пільговому вікні — збережено, але поза періодами проєктів
        ];

        var first = await SyncAsync(f);

        Assert.Equal(3, first.RowsUpserted);
        // ✎ fx-flert-sync-months-outside-project (AC-1): 202701 (the grace window) lies outside every project — not queued.
        Assert.Equal([202603], first.EnqueuedPeriods);
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(3, await db.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == f.SubjectId));
            var state = await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId);
            Assert.Equal(("Succeeded", 3), (state.LastStatus, state.SourceRows));
            Assert.Equal(Utc(2027, 1, 10).AddHours(1), state.WatermarkModified);
        }

        // Людина 10.12: один рядок — у двох проєктах; рядок у пільговому вікні — поза проєктами.
        var scope = await ScopeAsync(f);
        Assert.Equal([f.ProjectA, f.ProjectB], scope["E1"]);
        Assert.Equal([f.ProjectA], scope["E2"]);
        Assert.Empty(scope["E3"]);

        // Прогін рахує рядок ОДИН раз, хоч його бачать два проєкти.
        var run = await RunAsync(f, 202603);
        Assert.Equal((2, 2), (run.SourceRows, run.ResultRows));

        // Подія E2 зникла з джерела → рядок видалено, відкритий березень — знову в черзі.
        // ✎ fx-calc-streams-live-ready (AC-2): звірка — тим самим запитом, що й читання: джерело віддає E1 і E3 (незмінені).
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 10m), Row("E3", Utc(2027, 1, 10), "North", 1m)];
        var second = await SyncAsync(f);
        Assert.Equal(1, second.RowsDeleted);
        Assert.Equal([202603], second.EnqueuedPeriods);
        await using var check = f.Builder.CreateContext();
        Assert.Equal(["E1", "E3"], await check.CalcSubjectSourceRows.Where(r => r.CalcSubjectId == f.SubjectId)
            .OrderBy(r => r.RowKey).Select(r => r.RowKey).ToListAsync());
    }

    /// <summary>
    /// ✎ sync-months-outside-project (AC-1), the OLD stream rules (links are not enforced): a month outside every linked project stays
    /// dirty; once a project of that year is linked, the next sync queues it, although the source rows did not change.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Місяць_поза_проєктами_лишається_брудним_і_ставиться_коли_прив_язано_проєкт_його_року()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 10m), Row("E3", Utc(2027, 1, 10), "North", 1m)];
        Assert.Equal([202603], (await SyncAsync(f)).EnqueuedPeriods);
        Assert.Equal([202701], await DirtyAsync(f));
        Assert.Empty((await SyncAsync(f)).EnqueuedPeriods);
        Assert.Equal([202701], await DirtyAsync(f));

        var next = await LinkYear2027Async(f);
        await using (var db = f.Builder.CreateContext())
        {
            Assert.NotEqual(StreamEnforcement.Enforced, await db.Projects.Where(p => p.Id == next).Select(p => p.StreamEnforcement).SingleAsync());
        }

        Assert.Equal([202701], (await SyncAsync(f)).EnqueuedPeriods);
        Assert.Empty(await DirtyAsync(f));
    }

    /// <summary>
    /// ✎ sync-months-outside-project: a stream with NO linked project (e.g. a shadow stream for the parity check) has no «outside» — all as
    /// before: the sync queues its dirty months, a person can run it, nothing is marked, the approval is allowed.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Потік_без_жодної_прив_язки_працює_як_раніше()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 10m), Row("E3", Utc(2027, 1, 10), "North", 1m)];
        await SyncAsync(f);
        Assert.Equal([202701], await DirtyAsync(f));
        await using (var db = f.Builder.CreateContext())
        {
            await db.CalcSubjectProjectFilters.Where(l => l.CalcSubjectId == f.SubjectId).ExecuteDeleteAsync();
            await db.CalcSubjectProjects.Where(l => l.CalcSubjectId == f.SubjectId).ExecuteDeleteAsync();
        }

        Assert.Equal([202701], (await SyncAsync(f)).EnqueuedPeriods);
        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        await using (var db = f.Builder.CreateContext())
        {
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            await CalcSubjectMonthProbe
                .Service(db, Now, scope.ServiceProvider.GetRequiredService<ICalcSubjectSyncStore>(), jobs)
                .StartRunAsync(f.SubjectId, 202701, default);
            await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
                CalcSubjectService.TargetKey(f.SubjectId, 202701), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        }

        await RunAsync(f, 202701);

        // Even a month left dirty (a job that could not be queued) is not marked: this rule does not apply to a stream without links.
        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICalcSubjectSyncStore>().MarkDirtyAsync(f.SubjectId, 202701, default);
        }

        await using (var db = f.Builder.CreateContext())
        {
            Assert.False((await CalcSubjectMonthProbe.MonthAsync(db, f.SubjectId, 202701, Now)).GetProperty("OutsideProjects").GetBoolean());
        }

        await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, 202701, null, Now);
    }

    private static async Task<IReadOnlyList<int>> DirtyAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        return (await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId)).Dirty();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Порожнє_джерело_нічого_не_видаляє()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m), Row("E2", Utc(2026, 4, 5), "North", 2m)];
        await SyncAsync(f);

        f.View.Rows = [];
        var result = await SyncAsync(f);

        Assert.Equal((0, 2), (result.RowsDeleted, result.SkippedDeletes));
        await using var db = f.Builder.CreateContext();
        Assert.Equal(2, await db.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == f.SubjectId));
        var state = await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId);
        Assert.Equal(2, state.SkippedDeletes);
        Assert.Contains(SyncPlan.SourceEmptyReason, state.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ integ-pi-sync-own-query (D-32): два «інстанси» (окремі контейнери зі СВОЄЮ чергою процесу) на одній базі. Поки перший
    /// читає джерело, другий отримує «джерело зайняте» (задача синку відкладається) і стан потоку не чіпає; після завершення
    /// першого — проходить.
    /// </summary>
    /// <remarks>Мутація: лок джерела не береться — другий синк проходить одночасно з першим (винятку немає).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-7")]
    public async Task Другий_інстанс_отримує_зайнято_поки_перший_синхронізує_джерело()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m)];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.View.BeforeRead = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        var first = Task.Run(() => SyncAsync(f, ownGate: true));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
        try
        {
            var busy = await Assert.ThrowsAsync<CalcSubjectSourceBusyException>(() => SyncAsync(f, ownGate: true));
            Assert.Equal(await DataSourceIdAsync(f), busy.DataSourceId);
            await using var db = f.Builder.CreateContext();
            Assert.False(await db.CalcSubjectSyncStates.AnyAsync(s => s.CalcSubjectId == f.SubjectId && s.LastStatus == "Failed"));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(1, (await first.WaitAsync(TimeSpan.FromSeconds(60))).RowsUpserted);
        f.View.BeforeRead = null;
        Assert.Equal(0, (await SyncAsync(f, ownGate: true)).RowsUpserted);
    }

    /// <summary>Лок джерела звільняється і після збою синку, і після скасування: наступний «інстанс» синхронізує одразу.</summary>
    /// <remarks>Мутація: лок не звільняється на винятку — наступний синк отримує «зайнято».</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-7")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Лок_джерела_звільнено_після_збою_і_після_скасування(bool cancelled)
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m)];
        f.View.Failure = cancelled ? new OperationCanceledException("cancelled (test)") : new InvalidOperationException("view read failed");

        await Assert.ThrowsAnyAsync<Exception>(() => SyncAsync(f, ownGate: true));

        // Лок вільний: його бере стороння сесія без очікування.
        await using (var probe = await Ecr.Infrastructure.Jobs.SqlDistributedLock.TryAcquireAsync(
            sql.ConnectionString, Ecr.Infrastructure.Jobs.CalcSubjectSourceLock.Resource(await DataSourceIdAsync(f)), CancellationToken.None))
        {
            Assert.NotNull(probe);
        }

        f.View.Failure = null;
        Assert.Equal(1, (await SyncAsync(f, ownGate: true)).RowsUpserted);
    }

    /// <summary>
    /// Місяць не вклався в тайм-аут шматка навіть частинами (✎ integ-pi-sync-b71: поділ на половини до доби, не більше шести
    /// тайм-аутів на гілку, далі <c>SourceReadTimeoutException</c> без повтору задачі):
    /// лок джерела звільнено — наступний «інстанс» синхронізує одразу, стан потоку — <c>Failed</c>.
    /// </summary>
    /// <remarks>Мутація: лок не звільняється на винятку — стороння сесія його не бере.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-7")]
    public async Task Лок_джерела_звільнено_після_тайм_ауту_місяця()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m)];
        var attempts = 0;
        f.View.BeforeRead = ct =>
        {
            Interlocked.Increment(ref attempts);
            return Task.Delay(Timeout.Infinite, ct);
        };

        await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(
            () => SyncAsync(f, ownGate: true, options: new CalcSubjectSyncOptions(TimeSpan.FromMilliseconds(200), TimeSpan.Zero)));

        Assert.Equal(6, Volatile.Read(ref attempts)); // місяць і перші половини вглиб — межа шести тайм-аутів на гілку
        await using (var probe = await Ecr.Infrastructure.Jobs.SqlDistributedLock.TryAcquireAsync(
            sql.ConnectionString, Ecr.Infrastructure.Jobs.CalcSubjectSourceLock.Resource(await DataSourceIdAsync(f)), CancellationToken.None))
        {
            Assert.NotNull(probe);
        }

        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal("Failed", (await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId)).LastStatus);
        }

        f.View.BeforeRead = null;
        Assert.Equal(1, (await SyncAsync(f, ownGate: true)).RowsUpserted);
    }

    /// <summary>Задача синку: «джерело зайняте» — відкладення (не збій і не ретрай) з іменем лока джерела.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-7")]
    public async Task Задача_синку_відкладається_коли_джерело_тримає_інший_інстанс()
    {
        var f = await ArrangeAsync();
        var resource = Ecr.Infrastructure.Jobs.CalcSubjectSourceLock.Resource(await DataSourceIdAsync(f));
        await using var other = await Ecr.Infrastructure.Jobs.SqlDistributedLock.TryAcquireAsync(sql.ConnectionString, resource, CancellationToken.None);
        Assert.NotNull(other);
        await using var provider = Provider(f.View, ownGate: true);
        await using var scope = provider.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<Ecr.Application.Calculations.Subjects.ICalcSubjectSyncJob>();

        var deferred = await Assert.ThrowsAsync<Ecr.Infrastructure.Jobs.JobDeferredException>(
            () => job.ExecuteAsync(new CalcSubjectSyncRequest(f.SubjectId, 7), Substitute.For<IJobProgress>(), CancellationToken.None));

        Assert.Equal(resource, deferred.Resource);
        Assert.Equal(Ecr.Infrastructure.Jobs.CalcSubjectSyncJob.BusyDelay, deferred.Delay);
    }

    private static async Task<int> DataSourceIdAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        return await db.CalcSubjects.AsNoTracking().Where(s => s.Id == f.SubjectId).Select(s => s.DataSourceId).SingleAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Збій_читання_лишає_водяний_знак_і_рядки()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m)];
        await SyncAsync(f);

        f.View.Failure = new InvalidOperationException("view read failed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(f));

        await using var db = f.Builder.CreateContext();
        var state = await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId);
        Assert.Equal("Failed", state.LastStatus);
        Assert.Equal(Utc(2026, 3, 5).AddHours(1), state.WatermarkModified);
        Assert.Equal(1, await db.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == f.SubjectId));
    }

    /// <remarks>review MED-3: звʼязок потоку з проєктом (FK Restrict) не блокує видалення проєкту — прибирається разом із ним.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Видалення_проєкту_прибирає_його_звʼязки_з_потоком_а_потік_лишає()
    {
        var f = await ArrangeAsync();
        ProjectPurgeFacts? facts = null;
        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Ecr.Infrastructure.Persistence.EcrDbContext>();
            var store = scope.ServiceProvider.GetRequiredService<IProjectPurgeStore>();
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                facts = (await store.ReadFactsAsync(f.ProjectB, lockForDelete: true, CancellationToken.None))!;
                await store.PurgeAsync(f.ProjectB, [.. facts.Documents.Select(d => d.DocumentId)], CancellationToken.None);
                await tx.CommitAsync();
            });
        }

        Assert.Empty(facts!.Dependants); // звʼязок — не блокер видалення
        Assert.StartsWith("STREAM_", Assert.Single(facts.CalcSubjectStreams!), StringComparison.Ordinal); // і названий у перегляді
        await using var check = f.Builder.CreateContext();
        Assert.False(await check.Projects.AnyAsync(p => p.Id == f.ProjectB));
        Assert.False(await check.CalcSubjectProjects.AnyAsync(l => l.ProjectId == f.ProjectB));
        Assert.False(await check.CalcSubjectProjectFilters.AnyAsync(l => l.ProjectId == f.ProjectB));
        Assert.True(await check.CalcSubjectProjects.AnyAsync(l => l.ProjectId == f.ProjectA && l.CalcSubjectId == f.SubjectId));
        Assert.True(await check.CalcSubjects.AnyAsync(x => x.Id == f.SubjectId));
    }

    /// <summary>
    /// ✎ project-window (етап 4, §7.8; рішення 16-B): остаточне видалення проєкту прибирає дані НЕдовідкового потоку за місяці
    /// цього проєкту (рядки, запуски, результати, розбіжності, стани місяців) і записи «рік → проєкт-джерело» на нього; у
    /// фактах перед видаленням — кількості. Сусідній рік (інший проєкт того самого потоку) і довідковий потік не зачеплено.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): прибрати <c>PurgeStreamDataAsync</c> — червоніють «рядки/запуски 2026 зникли»; прибрати відсів
    /// місяців інших прив'язок чи фільтр ключів — червоніє «2027 на місці»; прибрати умову «не довідковий» — червоніє рядок
    /// довідкового потоку; прибрати <c>DELETE calc.CalcSubjectSourceProject</c> — видалення падає на FK (547 → 409).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Видалення_проєкту_прибирає_дані_потоку_його_місяців_і_не_чіпає_сусідній_рік_і_довідковий_потік()
    {
        var f = await ArrangeAsync();
        int referenceId;
        await using (var db = f.Builder.CreateContext())
        {
            // A — 2026 рік, B — 2027: у кожного місяця потоку рівно один власник.
            _ = await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.Project SET PeriodStart = '2026-01-01', PeriodEnd = '2026-12-31', [Year] = 2026 WHERE Id = {f.ProjectA};
                UPDATE doc.Project SET PeriodStart = '2027-01-01', PeriodEnd = '2027-12-31', [Year] = 2027 WHERE Id = {f.ProjectB};
                UPDATE calc.CalcSubject SET SourceProjectId = {f.ProjectA} WHERE Id = {f.SubjectId};
                """);
            var subject = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Id == f.SubjectId);
            var reference = new CalcSubject(
                "REF_" + subject.Code, "Reference", subject.DataSourceId, string.Empty, "K", "T", null, CalcSubjectGrain.Event, null,
                new CalcSubjectStreamSettings(subject.SourceEntityId!.Value, "K", null, null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null));
            db.CalcSubjects.Add(reference);
            await db.SaveChangesAsync();
            referenceId = reference.Id;
            db.CalcSubjectProjects.Add(new CalcSubjectProject(referenceId, f.ProjectA, 0, 0));
            db.CalcSubjectSourceProjects.AddRange(
                new CalcSubjectSourceProject(f.SubjectId, 2026, f.ProjectA),
                new CalcSubjectSourceProject(f.SubjectId, 2027, f.ProjectB));
            db.CalcSubjectIssues.AddRange(
                new CalcSubjectIssue(f.SubjectId, 202603, "E1", CalcSubjectIssue.SourceChangedAfterWindowKind, Now, null),
                new CalcSubjectIssue(f.SubjectId, 202703, "E3", CalcSubjectIssue.SourceChangedAfterWindowKind, Now, null));
            foreach (var (stream, key, time) in new[] { (f.SubjectId, "E1", Utc(2026, 3, 5)), (f.SubjectId, "E3", Utc(2027, 3, 5)), (referenceId, "R1", Utc(2026, 3, 5)) })
            {
                var row = new CalcSubjectSourceRow(stream, key);
                var json = CalcSubjectValues.ToJson([new("EventId", key), new("Field", "North"), new("Volume", 10m)]);
                row.Set(key, time, (time.Year * 100) + time.Month, time, null, json, CalcSubjectValues.Hash(json), Now);
                db.CalcSubjectSourceRows.Add(row);
            }

            await db.SaveChangesAsync();
        }

        Assert.Equal(1, (await RunAsync(f, 202603)).ResultRows);
        Assert.Equal(1, (await RunAsync(f, 202703)).ResultRows);
        await ApproveAsync(f, 202603); // погоджений місяць видаляється без блокування (рішення 14.12) — але порахований

        ProjectPurgeFacts? facts = null;
        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Ecr.Infrastructure.Persistence.EcrDbContext>();
            var store = scope.ServiceProvider.GetRequiredService<IProjectPurgeStore>();
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                facts = (await store.ReadFactsAsync(f.ProjectA, lockForDelete: true, CancellationToken.None))!;
                await store.PurgeAsync(f.ProjectA, [.. facts.Documents.Select(d => d.DocumentId)], CancellationToken.None);
                await tx.CommitAsync();
            });
        }

        // Факти перед видаленням: лише місяці проєкту A недовідкового потоку (довідковий R1 не рахується).
        Assert.Equal(new ProjectPurgeStreamCounts(SourceRows: 1, Runs: 1, Results: 1, Issues: 1, Periods: 1, SourceProjectYears: 1, ApprovedPeriods: 1), facts!.CalcSubjectStreamData);

        await using var check = f.Builder.CreateContext();
        Assert.False(await check.Projects.AnyAsync(p => p.Id == f.ProjectA));
        Assert.Equal(["E3"], await check.CalcSubjectSourceRows.Where(r => r.CalcSubjectId == f.SubjectId).Select(r => r.RowKey).ToListAsync());
        Assert.Equal([202703], await check.CalculationRuns.Where(r => r.CalcSubjectId == f.SubjectId).Select(r => r.PeriodKey!.Value).ToListAsync());
        Assert.Equal([202703], await check.CalculationResults.Where(r => r.CalcSubjectId == f.SubjectId).Select(r => r.PeriodKey).ToListAsync());
        Assert.Equal([202703], await check.CalcSubjectIssues.Where(i => i.CalcSubjectId == f.SubjectId).Select(i => i.PeriodKey).ToListAsync());
        Assert.Equal([202703], await check.CalcSubjectPeriods.Where(p => p.CalcSubjectId == f.SubjectId).Select(p => p.PeriodKey).ToListAsync());
        var year = await check.CalcSubjectSourceProjects.AsNoTracking().SingleAsync(x => x.CalcSubjectId == f.SubjectId);
        Assert.Equal(((short)2027, f.ProjectB), (year.Year, year.ProjectId));
        Assert.Null(await check.CalcSubjects.Where(s => s.Id == f.SubjectId).Select(s => s.SourceProjectId).SingleAsync());
        Assert.True(await check.CalcSubjectProjects.AnyAsync(l => l.ProjectId == f.ProjectB && l.CalcSubjectId == f.SubjectId));

        // Довідковий потік: прив'язку знято разом із проєктом, рядки на місці.
        Assert.False(await check.CalcSubjectProjects.AnyAsync(l => l.CalcSubjectId == referenceId));
        Assert.Equal(1, await check.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == referenceId));

        // Сусідній рік рахується далі.
        Assert.Equal(1, (await RunAsync(f, 202703)).ResultRows);
    }

    /// <remarks>
    /// review LOW-2: погоджені періоди читаються В ТРАНЗАКЦІЇ запису — план, зроблений поки період був відкритий, не змінює й
    /// не видаляє рядки періоду, погодженого між плануванням і записом: лише проблема B69.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Запис_синку_перевіряє_погодження_у_своїй_транзакції()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m), Row("E2", Utc(2026, 3, 6), "North", 2m)];
        await SyncAsync(f);
        await RunAsync(f, 202603);
        await ApproveAsync(f, 202603);

        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICalcSubjectSyncStore>();
            var state = await store.FindSyncStateAsync(f.SubjectId, default);
            await store.CommitSyncAsync(
                new CalcSubjectSyncWrite(
                    f.SubjectId, [new CalcSubjectRowWrite("E1", "E1", Utc(2026, 3, 5), 202603, null, Utc(2026, 3, 9), "{}", "changed")],
                    ["E2"], [], state!.RangeSignature!, Utc(2026, 3, 9), true, 1, 0, 0, null, Now),
                default);
        }

        await using var db = f.Builder.CreateContext();
        var rows = await db.CalcSubjectSourceRows.AsNoTracking().Where(r => r.CalcSubjectId == f.SubjectId).OrderBy(r => r.RowKey).ToListAsync();
        Assert.Equal(["E1", "E2"], rows.Select(r => r.RowKey));
        Assert.NotEqual("changed", rows[0].ValuesHash);
        Assert.Equal(2, await db.CalculationIssues.CountAsync(
            i => i.CalcSubjectId == f.SubjectId && i.Kind == CalculationIssue.SourceChangedAfterApprovalKind));
    }

    /// <remarks>
    /// review MED-4: зміна в погодженому періоді — лише проблема, і водяний знак її проходить; після повторного відкриття періоду
    /// наступний синк мусить її підхопити, а не загубити.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відкладена_зміна_погодженого_періоду_доходить_після_повторного_відкриття()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m), Row("E2", Utc(2026, 4, 5), "North", 1m)];
        await SyncAsync(f);
        await RunAsync(f, 202603);
        await ApproveAsync(f, 202603);

        // E1 змінено в джерелі пізніше за водяний знак; E2 — ще пізніше (водяний знак проходить E1).
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 7m, Utc(2026, 6, 1)), Row("E2", Utc(2026, 4, 5), "North", 2m, Utc(2026, 6, 2))];
        var approved = await SyncAsync(f);
        Assert.Equal(1, approved.ApprovedConflicts);
        Assert.DoesNotContain(202603, approved.EnqueuedPeriods);

        await ReopenAsync(f, 202603);
        var reopened = await SyncAsync(f);

        Assert.Contains(202603, reopened.EnqueuedPeriods);
        await using var db = f.Builder.CreateContext();
        var e1 = await db.CalcSubjectSourceRows.AsNoTracking().SingleAsync(r => r.CalcSubjectId == f.SubjectId && r.RowKey == "E1");
        Assert.Contains("7", e1.ValuesJson, StringComparison.Ordinal);
    }

    /// <remarks>
    /// review MED-1: прогін ставиться ПІСЛЯ коміту; збій постановки не губить «брудний» період — він записаний у стані синку
    /// тією ж транзакцією, і наступний синк ставить його, навіть коли нових змін немає.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Збій_постановки_прогону_не_губить_змінений_період()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m)];
        var broken = Substitute.For<IBackgroundJobScheduler>();
        broken.EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromException<string>(new InvalidOperationException("queue down")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(f, broken));

        var next = await SyncAsync(f);

        Assert.Equal(0, next.RowsUpserted);
        Assert.Equal([202603], next.EnqueuedPeriods);
    }

    /// <remarks>review LOW-3: FK потоку на сутність джерела й правила на методологію — з індексом (перевірки видалення й пошук).</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("CalcSubject", "SourceEntityId")]
    [InlineData("CalcSubjectMethodologyRule", "MethodologyId")]
    public async Task Ключі_потоку_мають_індекс(string table, string column)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
        await using var db = builder.CreateContext();
        var count = await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value
              FROM sys.index_columns ic
              JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
             WHERE ic.object_id = OBJECT_ID(N'calc.' + {table}) AND ic.key_ordinal = 1 AND COL_NAME(ic.object_id, ic.column_id) = {column}
            """).SingleAsync();
        Assert.True(count > 0, $"calc.{table}.{column}: немає індексу з цією колонкою першою");
    }

    /// <summary>
    /// ✎ PERF-4 (аудит calc-perf): запис синку — короткими транзакціями. Збій посеред запису (другий пакет із трьох): перший
    /// пакет уже записано, але водяний знак і підпис діапазону НЕ зрушили (стан не «Succeeded»), а змінені періоди вже брудні —
    /// прогону не загубити. Повтор того самого запису доводить стан до того самого, що й запис без збою. До правки (одна
    /// транзакція) після збою не лишалось жодного рядка і брудних періодів — перевірки «перший пакет записано» й «брудні» червоні.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Перерваний_запис_не_рухає_водяний_знак_а_повтор_сходиться()
    {
        var f = await ArrangeAsync();
        var rows = Enumerable.Range(0, 2500)
            .Select(i => new CalcSubjectRowWrite(
                $"R{i:D4}", $"R{i:D4}", Utc(2026, 3, 5), 202603, null, Utc(2026, 3, 6), "{\"V\":1}", new string('a', 64)))
            .ToList();
        var write = new CalcSubjectSyncWrite(
            f.SubjectId, rows, [], [], "sig;", Utc(2026, 3, 6), true, rows.Count, 0, 0, null, Now, [202603]);

        var failing = new FailOnRowKey("R1500");
        await using (var db = new Ecr.Infrastructure.Persistence.EcrDbContext(new DbContextOptionsBuilder<Ecr.Infrastructure.Persistence.EcrDbContext>()
                         .UseSqlServer(sql.ConnectionString).AddInterceptors(failing).Options))
        {
            var store = new Ecr.Infrastructure.Persistence.CalcSubjectSyncStore(db, Substitute.For<ICalcSubjectStore>());
            await Assert.ThrowsAsync<DbUpdateException>(() => store.CommitSyncAsync(write, CancellationToken.None));
        }

        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(1000, await db.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == f.SubjectId));
            var state = await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId);
            Assert.Null(state.WatermarkModified);
            Assert.Null(state.RangeSignature);
            Assert.NotEqual("Succeeded", state.LastStatus);
            Assert.Equal([202603], state.Dirty());
        }

        await using (var db = f.Builder.CreateContext())
        {
            var commit = await new Ecr.Infrastructure.Persistence.CalcSubjectSyncStore(db, Substitute.For<ICalcSubjectStore>())
                .CommitSyncAsync(write, CancellationToken.None);
            Assert.Equal([202603], commit.DirtyPeriods);
        }

        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(2500, await db.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == f.SubjectId));
            var state = await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId);
            Assert.Equal((Utc(2026, 3, 6), "sig;", "Succeeded", 2500), (state.WatermarkModified, state.RangeSignature, state.LastStatus, state.SourceRows));
            Assert.Equal([202603], state.Dirty());
        }
    }

    /// <summary>Збій команди, що пише рядок із заданим ключем (параметр команди).</summary>
    private sealed class FailOnRowKey(string rowKey) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Fail(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Fail(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Fail(System.Data.Common.DbCommand command)
        {
            if (command.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.Parameters.Cast<System.Data.Common.DbParameter>().Any(p => rowKey.Equals(p.Value as string, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("перерваний запис (тест)");
            }
        }
    }

    /// <summary>
    /// ✎ project-window (етап 4c, §7.4): під новими правилами (<c>StreamEnforcement = 1</c>) місяць, чий проєкт-власник поза
    /// вікном, заморожено — синк не пише, не видаляє й не ставить прогін; розбіжності — у <c>calc.CalcSubjectIssue</c>
    /// (без дублів на кожному синку). Вікно продовжено — відкладені зміни застосовано, розбіжності закрито.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): у сховищі не писати розбіжності потоку — червона кількість записів; не закривати їх після
    /// розморожування — червоне «розбіжності закрито».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Місяць_власника_поза_вікном_заморожено_розбіжності_записано_а_після_продовження_вікна_зміни_дійшли()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m), Row("E2", Utc(2026, 3, 6), "North", 2m)];
        await SyncAsync(f);

        // Один власник місяця (прив'язку B прибрано), нові правила, вікно закрите: зміщення 0 → кінець вікна 01.01.2027.
        // ✎ етап 4d (23-A): проєкт активний — місяці чернетки під новими правилами «без проєкту» й не ставляться на розрахунок.
        await using (var db = f.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"DELETE calc.CalcSubjectProjectFilter WHERE CalcSubjectId = {f.SubjectId} AND ProjectId = {f.ProjectB}");
            await db.Database.ExecuteSqlAsync($"DELETE calc.CalcSubjectProject WHERE CalcSubjectId = {f.SubjectId} AND ProjectId = {f.ProjectB}");
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET StreamEnforcement = 1, WindowOffsetDays = 0, [Status] = 1 WHERE Id = {f.ProjectA}");
        }

        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            var link = Assert.Single(await scope.ServiceProvider.GetRequiredService<ICalcSubjectStreamAdminStore>().ProjectsAsync(f.SubjectId, default));
            Assert.Equal(
                (true, false, (DateTime?)new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc)),
                (link.Enforced, link.Archived, link.WindowEndsAtUtc));
        }

        // E1 змінено, E2 зникла, E4 нова — усе в замороженому березні.
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 7m, Utc(2026, 6, 1)), Row("E4", Utc(2026, 3, 7), "North", 3m, Utc(2026, 6, 2))];
        var frozen = await SyncAsync(f);
        var again = await SyncAsync(f);

        Assert.Equal((0, 0, 3), (frozen.RowsUpserted, frozen.RowsDeleted, frozen.ApprovedConflicts));
        Assert.Empty(frozen.EnqueuedPeriods);
        Assert.Empty(again.EnqueuedPeriods);
        await using (var db = f.Builder.CreateContext())
        {
            var rows = await db.CalcSubjectSourceRows.AsNoTracking().Where(r => r.CalcSubjectId == f.SubjectId).OrderBy(r => r.RowKey).ToListAsync();
            Assert.Equal(["E1", "E2"], rows.Select(r => r.RowKey));
            Assert.DoesNotContain("7", rows[0].ValuesJson, StringComparison.Ordinal);

            var issues = await db.CalcSubjectIssues.AsNoTracking().Where(i => i.CalcSubjectId == f.SubjectId).OrderBy(i => i.RowKey).ToListAsync();
            Assert.Equal(
                [("E1", 202603, StreamFreeze.ChangedAfterWindowReason), ("E2", 202603, StreamFreeze.MissingAfterWindowReason), ("E4", 202603, StreamFreeze.ChangedAfterWindowReason)],
                issues.Select(i => (i.RowKey, i.PeriodKey, System.Text.Json.JsonDocument.Parse(i.Details!).RootElement.GetProperty("reason").GetString()!)));
            Assert.All(issues, i => Assert.Equal((CalcSubjectIssue.SourceChangedAfterWindowKind, (DateTime?)null), (i.Kind, i.ResolvedAt)));
            Assert.Equal(0, await db.CalculationIssues.CountAsync(i => i.CalcSubjectId == f.SubjectId));

            // Вікно продовжено: березень знову відкритий.
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET WindowOffsetDays = 400 WHERE Id = {f.ProjectA}");
        }

        var thawed = await SyncAsync(f);

        Assert.Contains(202603, thawed.EnqueuedPeriods);
        await using var check = f.Builder.CreateContext();
        var after = await check.CalcSubjectSourceRows.AsNoTracking().Where(r => r.CalcSubjectId == f.SubjectId).OrderBy(r => r.RowKey).ToListAsync();
        Assert.Equal(["E1", "E4"], after.Select(r => r.RowKey));
        Assert.Contains("7", after[0].ValuesJson, StringComparison.Ordinal);
        Assert.Equal(3, await check.CalcSubjectIssues.CountAsync(i => i.CalcSubjectId == f.SubjectId && i.ResolvedAt != null));
        Assert.Equal(0, await check.CalcSubjectIssues.CountAsync(i => i.CalcSubjectId == f.SubjectId && i.ResolvedAt == null));
    }

    /// <summary>
    /// ✎ project-window (етап 4c, §7.4): перевірки запису сховища беруть «заморожено» (погоджені ∪ заморожені проєктом), а
    /// не лише погоджені: запис і видалення в замороженому місяці, що дійшли до сховища повз план, не виконуються, місяць
    /// не стає брудним, розбіжність записано.
    /// </summary>
    /// <remarks>Мутація (локально): у пакетах сховища лишити самі погоджені — рядок змінено й видалено, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Запис_синку_не_чіпає_місяць_заморожений_проєктом()
    {
        var f = await ArrangeAsync();
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m), Row("E2", Utc(2026, 3, 6), "North", 2m), Row("E3", Utc(2026, 4, 6), "North", 2m)];
        await SyncAsync(f);
        var march = new HashSet<int> { 202603 };

        CalcSubjectSyncCommit commit;
        await using (var provider = Provider(f.View))
        await using (var scope = provider.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICalcSubjectSyncStore>();
            var state = await store.FindSyncStateAsync(f.SubjectId, default);
            commit = await store.CommitSyncAsync(
                new CalcSubjectSyncWrite(
                    f.SubjectId,
                    [
                        new CalcSubjectRowWrite("E1", "E1", Utc(2026, 3, 5), 202603, null, Utc(2026, 3, 9), "{}", "changed"),
                        new CalcSubjectRowWrite("E3", "E3", Utc(2026, 4, 6), 202604, null, Utc(2026, 4, 9), "{}", "changed"),
                    ],
                    ["E2"], [], state!.RangeSignature!, Utc(2026, 4, 9), true, 3, 0, 0, null, Now, [202603, 202604])
                {
                    Freeze = new StreamFreeze(march, new HashSet<int>(), march),
                },
                default);
        }

        Assert.Equal(2, commit.Conflicts);
        Assert.DoesNotContain(202603, commit.DirtyPeriods);
        Assert.Contains(202604, commit.DirtyPeriods);
        await using var db = f.Builder.CreateContext();
        var rows = await db.CalcSubjectSourceRows.AsNoTracking().Where(r => r.CalcSubjectId == f.SubjectId).OrderBy(r => r.RowKey).ToListAsync();
        Assert.Equal(["E1", "E2", "E3"], rows.Select(r => r.RowKey));
        Assert.NotEqual("changed", rows[0].ValuesHash);
        Assert.Equal("changed", rows[2].ValuesHash);
        Assert.Equal(
            ["E1", "E2"],
            await db.CalcSubjectIssues.AsNoTracking()
                .Where(i => i.CalcSubjectId == f.SubjectId && i.Kind == CalcSubjectIssue.SourceChangedAfterWindowKind)
                .OrderBy(i => i.RowKey).Select(i => i.RowKey).ToListAsync());
    }

    private async Task ApproveAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var period = await db.CalcSubjectPeriods.SingleAsync(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == periodKey);
        period.Approve(7, Now);
        await db.SaveChangesAsync();
    }

    private async Task ReopenAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE calc.CalcSubjectPeriod SET Status = 0, ApprovedAt = NULL, ApprovedByUserId = NULL WHERE CalcSubjectId = {f.SubjectId} AND PeriodKey = {periodKey}");
    }

    private sealed record Fixture(TestDocumentBuilder Builder, int SubjectId, int ProjectA, int ProjectB, FakeView View);

    private async Task<Fixture> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var projectA = (await builder.BuildAsync(periodKey: 202603, columnCount: 1, rowCount: 1)).ProjectId;
        var projectB = (await builder.BuildAsync(periodKey: 202603, columnCount: 1, rowCount: 1)).ProjectId;

        int methodologyId, dataSourceId, entityId;
        await using (var db = builder.CreateContext())
        {
            var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            var methodology = new Methodology(EcrCode.Create("ST_" + tag), Name("stream"));
            db.Methodologies.Add(methodology);
            var source = new DataSource(EcrCode.Create("SRCS_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            await db.SaveChangesAsync();

            var text = "rows from FLERT;\noutput Y: kg = row.Volume * 2;";
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
            version.SetScript(text, ScriptCompiler.Hash(text));
            version.Publish(2, "test", new DateOnly(2025, 1, 1), testsPassed: true, Now);
            db.MethodologyVersions.Add(version);
            var entity = new SourceEntity(source.Id, "VIEW_" + tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            var output = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unitId, 1);
            output.SetPerSubstance(false);
            db.MethodologyOutputs.Add(output);
            await db.SaveChangesAsync();
            (methodologyId, dataSourceId, entityId) = (methodology.Id, source.Id, entity.Id);
        }

        var config = new CalcSubjectStreamDto(
            null, "STREAM_" + tag, "Stream " + tag, dataSourceId, entityId, ["EventId"], null, methodologyId, "Event", true,
            "EventId", "Modified", null, null, null, null, "None", null, null, false, null,
            [], [], [], [],
            [
                new CalcSubjectProjectLinkDto(projectA, 0, 20, []),
                new CalcSubjectProjectLinkDto(projectB, 0, 0, [new CalcSubjectRuleDto("Field", "Equals", "North")]),
            ]);
        int subjectId;
        await using (var provider = Provider(new FakeView()))
        await using (var scope = provider.CreateAsyncScope())
        {
            subjectId = await scope.ServiceProvider.GetRequiredService<ICalcSubjectStreamAdminStore>().SaveAsync(null, config, default);
        }

        return new Fixture(builder, subjectId, projectA, projectB, new FakeView());
    }

    private static DateTime Utc(int y, int m, int d) => new(y, m, d, 10, 0, 0, DateTimeKind.Utc);

    private static object?[] Row(string id, DateTime start, string field, decimal volume, DateTime? modified = null)
        => [id, start, modified ?? start.AddHours(1), field, volume];

    private async Task<CalcSubjectSyncResult> SyncAsync(
        Fixture f, IBackgroundJobScheduler? jobs = null, bool ownGate = false, CalcSubjectSyncOptions? options = null)
    {
        await using var provider = Provider(f.View, jobs, ownGate, options);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CalcSubjectSyncHandler>().SyncAsync(f.SubjectId, 7, CancellationToken.None);
    }

    private async Task<CalcSubjectRunResult> RunAsync(Fixture f, int periodKey)
    {
        await using var provider = Provider(f.View);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>().RunAsync(f.SubjectId, periodKey, 7, CancellationToken.None);
    }

    private async Task<Dictionary<string, IReadOnlyList<int>>> ScopeAsync(Fixture f)
    {
        await using var provider = Provider(f.View);
        await using var scope = provider.CreateAsyncScope();
        var admin = scope.ServiceProvider.GetRequiredService<ICalcSubjectStreamAdminStore>();
        var links = await admin.ProjectsAsync(f.SubjectId, default);
        var rows = await admin.ReadAllRowsAsync(f.SubjectId, default);
        return rows.ToDictionary(
            r => r.RowKey,
            r => ProjectScope.ProjectsOf(r.RowDate, r.SourceTime, RowUnpacker.Lookup(CalcSubjectValues.FromJson(r.ValuesJson)), links));
    }

    private ServiceProvider Provider(
        FakeView view, IBackgroundJobScheduler? jobs = null, bool ownGate = false, CalcSubjectSyncOptions? options = null,
        Action<IServiceCollection>? extra = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton<ICurrentUser>(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddScoped(_ => jobs ?? Substitute.For<IBackgroundJobScheduler>());
        services.AddSingleton<IExternalTableSource>(view);
        services.AddSingleton<IExternalEventIdSource>(view);
        if (options is not null)
        {
            services.AddSingleton(options);
        }

        if (ownGate)
        {
            services.AddSingleton(new CalcSubjectSyncGate()); // окремий «інстанс»: своя черга процесу, спільна лише база
        }

        extra?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Вʼюха-підробка: EventId, StartTime, Modified, Field, Volume.</summary>
    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public Exception? Failure { get; set; }

        public Func<CancellationToken, Task>? BeforeRead { get; set; }

        public ExternalTransport Transport => ExternalTransport.Sql;

        public string DefaultRangeColumn => "StartTime";

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public async Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
        {
            if (BeforeRead is { } hook)
            {
                await hook(ct);
            }

            return await ReadAsync(parameters);
        }

        private Task<ExternalTable> ReadAsync(IReadOnlyDictionary<string, object?> parameters)
            => Failure is not null
                ? throw Failure
                : Task.FromResult(new ExternalTable(
                    ["EventId", "StartTime", "Modified", "Field", "Volume"],
                    [.. Rows
                        .Where(r => (DateTime)r[1]! >= (DateTime)parameters["PeriodStart"]! && (DateTime)r[1]! < (DateTime)parameters["PeriodEnd"]!) // як WHERE вʼюхи
                        .Where(r => !parameters.TryGetValue("Modified", out var mark) || mark is not DateTime m || (DateTime)r[2]! > m)
                        .Select(r => (IReadOnlyList<object?>)r)],
                    false));

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => "SELECT * FROM " + view;
    }
}
