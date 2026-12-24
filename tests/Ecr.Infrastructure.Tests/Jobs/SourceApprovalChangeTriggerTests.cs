// tests/Ecr.Infrastructure.Tests/Jobs/SourceApprovalChangeTriggerTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// B80 (N2a) → ✎ B179 L2: за зв'язкою <see cref="DocumentSourceState.ApprovedOnly"/> злиту задачу (зв'язка × рік × місяць)
/// ставлять остаточне затвердження, повернення із затвердженого і видалення документа-джерела будь-якої зв'язки
/// (<see cref="SourceApprovalChangeTrigger"/>), а хук завершення перерахунку (<see cref="SourceDocumentChangeHook"/>)
/// мовчить; за <c>Any</c> — навпаки. Замінює <c>Hse400SourceApprovalTriggerTests</c> (коди HSE400, ціль «довідник × рік»).
/// </summary>
/// <remarks>Справжня черга в базі; періоди 2099xx.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Directive", "B179")]
public sealed partial class SourceApprovalChangeTriggerTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const int Month = 3;
    private const int ActorId = 42;

    /// <summary>
    /// Пара в ОДНОМУ світі: за <c>Any</c> перерахунок джерела ставить, а затвердження — ні; за <c>ApprovedOnly</c> — навпаки.
    /// </summary>
    /// <remarks>
    /// Мутації: хук активний і за ApprovedOnly (прибрати фільтр стану <c>Any</c>) — рядок ApprovedOnly червоний; у тригері
    /// прибрати фільтр <c>ApprovedOnly</c> — рядок Any червоний.
    /// </remarks>
    [Theory]
    [InlineData(DocumentSourceState.Any, 1, 0)]
    [InlineData(DocumentSourceState.ApprovedOnly, 0, 1)]
    public async Task Перерахунок_і_затвердження_ставлять_залежно_від_стану_зв_язки(
        DocumentSourceState state, int byRecalculation, int byApproval)
    {
        var world = await ArrangeAsync(state);

        var recalculationJobs = Substitute.For<IBackgroundJobScheduler>();
        var approvalJobs = Substitute.For<IBackgroundJobScheduler>();
        await using (var db = Sql.CreateContext())
        {
            await new SourceDocumentChangeHook(db, recalculationJobs)
                .OnSucceededAsync(
                    new Dictionary<long, int[]> { [world.Source.DocumentId] = [SourceDependencyWorld.Period(Month)] }, 0,
                    CancellationToken.None);
            await new SourceApprovalChangeTrigger(db, approvalJobs).OnSourceSheetApprovalChangedAsync(
                world.Source.DocumentId, world.Source.SheetDefId, SourceDependencyWorld.Period(Month),
                SourceApprovalChange.Approved, ActorId, CancellationToken.None);
        }

        Assert.Equal(byRecalculation, Enqueued(recalculationJobs));
        Assert.Equal(byApproval, Enqueued(approvalJobs));
    }

    [Fact]
    public async Task ApprovedOnly_затвердження_і_повернення_ставлять_одну_злиту_задачу_місяця_з_автором()
    {
        var world = await ArrangeAsync(DocumentSourceState.ApprovedOnly);

        await using var host = NewHost();
        var trigger = new SourceApprovalChangeTrigger(host.Db, Scheduler(host));
        await trigger.OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Approved, ActorId, CancellationToken.None);

        var row = Assert.Single(await RowsAsync(world.BindingId));
        Assert.Equal(TargetKey(world.BindingId, Month), row.TargetKey);
        Assert.Equal("Queued", row.State);
        Assert.Equal(ActorId, row.CreatedByUserId);
        Assert.Contains($"\"sourceTemplateId\":{world.BindingId}", row.Payload, StringComparison.Ordinal);
        Assert.Contains($"\"month\":{Month}", row.Payload, StringComparison.Ordinal);
        Assert.Contains("approved", row.Payload, StringComparison.Ordinal);

        // Повернення із затвердженого, поки задача чекає, — та сама задача (злиття).
        await trigger.OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Reopened, ActorId, CancellationToken.None);
        Assert.Equal(row.JobId, Assert.Single(await RowsAsync(world.BindingId)).JobId);
    }

    /// <summary>
    /// B80 N5 (F13, D-554): затвердження З перекриттям адміністратора ставить ОКРЕМУ задачу (ключ <c>…-approved</c>) з ознакою
    /// <c>includeApproved</c>, автором і причиною в payload; без перекриття — звичайну; одна не зливається з іншою.
    /// </summary>
    /// <remarks>
    /// Мутації: у <c>EnqueueAsync</c> передати <c>includeApproved: false</c> у ключ — одна злита задача замість двох, червоний;
    /// не передавати <c>IncludeApproved</c>/<c>OverrideUserId</c>/<c>OverrideReason</c> у запит — червоний.
    /// </remarks>
    [Fact]
    public async Task Перекриття_адміністратора_ставить_окрему_задачу_з_ознакою_автором_і_причиною()
    {
        var world = await ArrangeAsync(DocumentSourceState.ApprovedOnly);

        await using var host = NewHost();
        var trigger = new SourceApprovalChangeTrigger(host.Db, Scheduler(host));
        var period = SourceDependencyWorld.Period(Month);
        await trigger.OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, period, SourceApprovalChange.Approved, ActorId, CancellationToken.None);
        await trigger.OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, period, SourceApprovalChange.Approved, ActorId,
            new ApprovedRecalculationOverride(ActorId, "Act 12", ConfirmedAt: new DateTime(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc)),
            CancellationToken.None);

        var rows = await RowsAsync(world.BindingId);
        Assert.Equal(2, rows.Count);
        var plain = Assert.Single(rows, r => r.TargetKey == TargetKey(world.BindingId, Month));
        Assert.DoesNotContain("\"includeApproved\":true", plain.Payload, StringComparison.Ordinal);
        var over = Assert.Single(rows, r => r.TargetKey == TargetKey(world.BindingId, Month) + "-appr");
        Assert.Contains("\"includeApproved\":true", over.Payload, StringComparison.Ordinal);
        Assert.Contains($"\"overrideUserId\":{ActorId}", over.Payload, StringComparison.Ordinal);
        Assert.Contains("\"overrideReason\":\"Act 12\"", over.Payload, StringComparison.Ordinal);
        Assert.Contains("\"overrideConfirmedAt\":\"2026-12-23T09:00:00Z\"", over.Payload, StringComparison.Ordinal);

        // Confirmed again while the job waits: one job, with the later moment and its reason; an earlier one changes nothing.
        foreach (var (reason, hour) in new[] { ("Act 13", 10), ("Act 11", 8) })
        {
            await trigger.OnSourceSheetApprovalChangedAsync(
                world.Source.DocumentId, world.Source.SheetDefId, period, SourceApprovalChange.Approved, ActorId,
                new ApprovedRecalculationOverride(ActorId, reason, ConfirmedAt: new DateTime(2026, 12, 23, hour, 0, 0, DateTimeKind.Utc)),
                CancellationToken.None);
        }

        over = Assert.Single(await RowsAsync(world.BindingId), r => r.TargetKey == TargetKey(world.BindingId, Month) + "-appr");
        Assert.Contains("\"overrideConfirmedAt\":\"2026-12-23T10:00:00Z\"", over.Payload, StringComparison.Ordinal);
        Assert.Contains("\"overrideReason\":\"Act 13\"", over.Payload, StringComparison.Ordinal);
    }

    /// <summary>
    /// B80 N5 (F13, D-554): явний перерахунок затверджених ставить задачу за зв'язкою у БУДЬ-ЯКОМУ стані (правка комірки
    /// пише за <c>Any</c>) з перекриттям; аркуш шаблону без зв'язки — 0 задач.
    /// </summary>
    /// <remarks>
    /// Мутації: у <c>ActiveBindingsAsync</c> прибрати <c>anyState</c> (завжди <c>ApprovedOnly</c>) — за <c>Any</c> повертає 0, червоний;
    /// прибрати фільтр <c>b.SourceTemplateId == sheet?.TemplateId</c> — чужий аркуш ставить задачу, червоний.
    /// </remarks>
    [Fact]
    public async Task Явний_перерахунок_затверджених_ставить_задачу_перекриття_за_зв_язкою_у_будь_якому_стані_а_чужий_аркуш_нічого()
    {
        var world = await ArrangeAsync(DocumentSourceState.Any);
        var other = await new SourceDependencyWorld(Sql).DocumentAsync([Month]);

        await using var host = NewHost();
        var trigger = new SourceApprovalChangeTrigger(host.Db, Scheduler(host));
        var period = SourceDependencyWorld.Period(Month);
        var ovr = new ApprovedRecalculationOverride(ActorId, "Act 12");

        Assert.Equal(0, await trigger.RequestApprovedDependentsRecalculationAsync(
            other.DocumentId, other.SheetDefId, period, ovr, CancellationToken.None));
        Assert.Empty(await RowsAsync(world.BindingId));

        Assert.Equal(1, await trigger.RequestApprovedDependentsRecalculationAsync(
            world.Source.DocumentId, world.Source.SheetDefId, period, ovr, CancellationToken.None));
        var row = Assert.Single(await RowsAsync(world.BindingId));
        Assert.Equal(TargetKey(world.BindingId, Month) + "-appr", row.TargetKey);
        Assert.Equal(ActorId, row.CreatedByUserId);
        Assert.Contains("\"includeApproved\":true", row.Payload, StringComparison.Ordinal);
    }

    /// <summary>Мутація: <c>PrepareDocumentDeletionAsync</c> повертає <c>null</c> завжди — червоний.</summary>
    [Fact]
    public async Task Видалення_документа_ставить_задачу_його_років_за_обох_станів()
    {
        var world = await ArrangeAsync(DocumentSourceState.ApprovedOnly);

        await using (var host = NewHost())
        {
            var trigger = new SourceApprovalChangeTrigger(host.Db, Scheduler(host));
            var deletion = await trigger.PrepareDocumentDeletionAsync(world.Source.DocumentId, CancellationToken.None);
            Assert.NotNull(deletion);
            Assert.Equal([SourceDependencyWorld.Year], deletion.Years);
            Assert.Equal([world.BindingId], deletion.SourceTemplateIds);

            await trigger.OnSourceDocumentDeletedAsync(deletion, ActorId, CancellationToken.None);
        }

        var row = Assert.Single(await RowsAsync(world.BindingId));
        Assert.Equal(TargetKey(world.BindingId, null), row.TargetKey);

        await SetStateAsync(world.BindingId, DocumentSourceState.Any);
        await using var db = Sql.CreateContext();
        var any = await new SourceApprovalChangeTrigger(db, Substitute.For<IBackgroundJobScheduler>())
            .PrepareDocumentDeletionAsync(world.Source.DocumentId, CancellationToken.None);
        Assert.Equal([SourceDependencyWorld.Year], any?.Years);
        Assert.Equal([world.BindingId], any?.SourceTemplateIds);
    }

    /// <summary>
    /// B181(2) H3: екземпляри таблиць КОПІЇ аркуша джерелом для залежних не є (завантажувач складу читає
    /// <c>SheetCopyId = null</c>), тож видалення документа, що має лише копію аркуша шаблону-джерела, перерахунок не ставить.
    /// </summary>
    /// <remarks>Мутація: прибрати <c>&amp;&amp; i.SheetCopyId == null</c> у <c>PrepareDocumentDeletionAsync</c> — червоний.</remarks>
    [Fact]
    public async Task ApprovedOnly_видалення_документа_лише_з_копією_аркуша_джерела_нічого_не_готує()
    {
        var world = await ArrangeAsync(DocumentSourceState.ApprovedOnly);

        await using (var db = Sql.CreateContext())
        {
            var original = new Ecr.Domain.Entities.Documents.DocumentSheet(world.Source.DocumentId, world.Source.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();

            // Усі екземпляри документа — екземпляри копії: оригінального аркуша з даними немає.
            await db.TableInstances.Where(i => i.DocumentId == world.Source.DocumentId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SheetCopyId, (long?)copy.Id));
        }

        await using var check = Sql.CreateContext();
        Assert.Null(await new SourceApprovalChangeTrigger(check, Substitute.For<IBackgroundJobScheduler>())
            .PrepareDocumentDeletionAsync(world.Source.DocumentId, CancellationToken.None));
    }

    /// <summary>Аварійний вимикач — біт <c>RecalculateDependents</c>: 0 — нічого з трьох дій.</summary>
    /// <remarks>Мутація: ігнорувати біт (прибрати <c>&amp;&amp; b.RecalculateDependents</c>) — червоний.</remarks>
    [Fact]
    public async Task Біт_перераховувати_вимкнено_нічого_не_ставиться()
    {
        var world = await ArrangeAsync(DocumentSourceState.ApprovedOnly);
        await new SourceDependencyWorld(Sql).SetRecalculateDependentsAsync(world.BindingId, false);

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = Sql.CreateContext();
        var trigger = new SourceApprovalChangeTrigger(db, jobs);
        await trigger.OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Approved, ActorId, CancellationToken.None);
        await trigger.OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Reopened, ActorId, CancellationToken.None);
        Assert.Null(await trigger.PrepareDocumentDeletionAsync(world.Source.DocumentId, CancellationToken.None));

        Assert.Equal(0, Enqueued(jobs));
    }

    [Fact]
    public async Task Аркуш_іншого_шаблону_нічого_не_ставить()
    {
        var world = await ArrangeAsync(DocumentSourceState.ApprovedOnly);
        var other = await new SourceDependencyWorld(Sql).DocumentAsync([Month]);

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = Sql.CreateContext();
        await new SourceApprovalChangeTrigger(db, jobs).OnSourceSheetApprovalChangedAsync(
            other.DocumentId, other.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Approved, ActorId, CancellationToken.None);

        Assert.Equal(0, Enqueued(jobs));
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (AC-2): затвердження і повернення документа-джерела в БУДЬ-ЯКОМУ стані (тут <c>Any</c>,
    /// де задачі впливу немає) і навіть з вимкненим бітом перерахунку ставлять злитий прохід штампів розрахунків-суб'єктів; аркуш
    /// шаблону, що не є джерелом, — ні. ⛔ RED до фіксу: прохід ставила лише задача впливу (ApprovedOnly + біт) — 0 викликів.
    /// Мутація: прибрати виклик <c>EnqueueSubjectSweepAsync</c> у тригері — червоне.
    /// </summary>
    [Fact]
    [Trait("Acceptance", "AC-2")]
    public async Task Затвердження_джерела_в_будь_якому_стані_ставить_прохід_розрахунків_суб_єктів()
    {
        var world = await ArrangeAsync(DocumentSourceState.Any);
        await new SourceDependencyWorld(Sql).SetRecalculateDependentsAsync(world.BindingId, false);
        var other = await new SourceDependencyWorld(Sql).DocumentAsync([Month]);

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = Sql.CreateContext();
        var trigger = new SourceApprovalChangeTrigger(db, jobs);
        await trigger.OnSourceSheetApprovalChangedAsync(
            other.DocumentId, other.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Approved, ActorId, CancellationToken.None);
        Assert.Equal(0, SubjectSweeps(jobs));

        await trigger.OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Approved, ActorId, CancellationToken.None);
        await trigger.OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Reopened, ActorId, CancellationToken.None);

        Assert.Equal(2, SubjectSweeps(jobs));
        await jobs.Received(2).EnqueueCoalescedAsync<Ecr.Application.Calculations.Subjects.ICalcSubjectCompositionJob>(
            Ecr.Application.Calculations.Subjects.CalcSubjectCompositionSweep.Target, null, Arg.Any<CancellationToken>(), null);
        Assert.Equal(0, Enqueued(jobs));
    }

    /// <summary>Збій постановки проходу не валить дію і не заважає задачі впливу (ApprovedOnly).</summary>
    [Fact]
    [Trait("Acceptance", "AC-2")]
    public async Task Збій_постановки_проходу_не_заважає_задачі_впливу()
    {
        var world = await ArrangeAsync(DocumentSourceState.ApprovedOnly);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<Ecr.Application.Calculations.Subjects.ICalcSubjectCompositionJob>(default!, default, default, default)
            .ReturnsForAnyArgs<string>(_ => throw new InvalidOperationException("queue down"));

        await using var db = Sql.CreateContext();
        await new SourceApprovalChangeTrigger(db, jobs).OnSourceSheetApprovalChangedAsync(
            world.Source.DocumentId, world.Source.SheetDefId, SourceDependencyWorld.Period(Month),
            SourceApprovalChange.Approved, ActorId, CancellationToken.None);

        Assert.Equal(1, Enqueued(jobs));
    }

    /// <summary>Постановки задачі впливу джерела (без проходу розрахунків-суб'єктів, у якого власний лічильник).</summary>
    private static int Enqueued(IBackgroundJobScheduler jobs) => Calls(jobs, typeof(IRegistryImpactRecalculationJob));

    private static int SubjectSweeps(IBackgroundJobScheduler jobs)
        => Calls(jobs, typeof(Ecr.Application.Calculations.Subjects.ICalcSubjectCompositionJob));

    private static int Calls(IBackgroundJobScheduler jobs, Type job)
        => jobs.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync)
                                           && c.GetMethodInfo().GetGenericArguments().SequenceEqual([job]));

    private static DbBackgroundJobScheduler Scheduler(Host host)
        => new(
            host.Queue,
            new QuartzJobScheduler(null, new JobProgressStore(host.Db), new SystemClock()),
            new JobQueueSignal());

    private static string TargetKey(int bindingId, int? month)
        => $"{nameof(IRegistryImpactRecalculationJob)}~{RegistryImpactRecalculationTarget.ForDirectSourceChange(bindingId, SourceDependencyWorld.Year, month, SourceDependencyWorld.ProjectOf(bindingId))}";

    private async Task<List<JobProgress>> RowsAsync(int bindingId)
    {
        var prefix = $"{nameof(IRegistryImpactRecalculationJob)}~src-t{bindingId}-";
        await using var db = Sql.CreateContext();
        return await db.JobProgresses.AsNoTracking().Where(p => p.TargetKey!.StartsWith(prefix)).ToListAsync();
    }

    private async Task<(TestDocument Source, int BindingId)> ArrangeAsync(DocumentSourceState state)
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, _) = world.Link();
        var source = await world.DocumentAsync([Month]);
        return (source, await world.BindingAsync(source.TemplateId, registryId, state));
    }

    private async Task SetStateAsync(int bindingId, DocumentSourceState state)
    {
        await using var db = Sql.CreateContext();
        await db.Templates.Where(b => b.Id == bindingId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.SourceState, state));
    }
}
