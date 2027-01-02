// tests/Ecr.Infrastructure.Tests/Jobs/SourceCascadePendingGateQuartzTests.cs
using System.Collections.Specialized;
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Quartz;
using Quartz.Impl;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ D-567 (4), b10: F5 і для Quartz у пам'яті (<c>D-563</c>: дозволений малим інсталяціям; live — Quartz/InProcess).
/// Задачі ставить СПРАВЖНІЙ <see cref="QuartzJobScheduler"/> (не запущений — задача чекає) зі справжнім
/// <see cref="JobProgressStore"/>: рядок дзеркала без цілі й payload, <c>JobId = {тип}~{ціль}~{guid}</c>. Ворота бачать
/// каскад споживача, власний перерахунок джерела (<c>-auto</c>, період — з цілі) і задачу впливу зв'язки; скасована — ні.
/// </summary>
/// <remarks>
/// ⛔ ДОКАЗ (локально, не в коміті): прибрати з <c>SourceCascadePendingGate</c> обчислення цілі з <c>JobId</c>
/// (<c>EffectiveTarget</c> → <c>q.TargetKey</c>) — червоні всі три «тримає».
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F5")]
[Trait("Decision", "D-567")]
public sealed class SourceCascadePendingGateQuartzTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Каскад_споживача_у_Quartz_тримає_місяць_а_скасований_ні()
    {
        var w = await ArrangeAsync();
        await using var q = await QuartzAsync();

        Assert.False(await PendingAsync(w, w.Consumer));

        var jobId = (await Trigger(q.Jobs).RequestDependentsAsync(w.Consumer.DocumentId, w.Consumer.PeriodKey, CancellationToken.None))!;
        Assert.StartsWith(
            $"{nameof(IRecalculationJob)}~{CalculationTrigger.DependentsTargetOf(w.Consumer.DocumentId, w.Consumer.PeriodKey)}~",
            jobId,
            StringComparison.Ordinal);
        var row = await RowAsync(jobId);
        Assert.Equal(("Queued", (string?)null, (string?)null), row);

        Assert.True(await PendingAsync(w, w.Consumer));
        Assert.False(await PendingAsync(w, w.Other)); // парно: чужий документ

        await q.Jobs.CancelAsync(jobId, CancellationToken.None);
        Assert.Equal("Cancelled", (await RowAsync(jobId)).State);
        Assert.False(await PendingAsync(w, w.Consumer));
    }

    /// <summary>
    /// Той самий шлях, що репетиція W15z (`f5-natural-w15z.ps1`): правка джерела → хук → <c>RequestSourceCascadeAsync</c>; у
    /// Quartz черга періодів не об'єднує, тож рядок дзеркала — <c>IRecalculationJob~doc{id}-p{період}-dependents~{guid}</c>
    /// без TargetKey. Місяць чекає і поки задача чекає (Queued), і поки виконується (Running — ті самі виклики
    /// <see cref="JobProgressStore"/>, що робить <c>QuartzJobAdapter</c>); завершена — ні.
    /// </summary>
    [Fact]
    public async Task Каскад_від_правки_джерела_у_Quartz_тримає_місяць_у_Queued_і_Running()
    {
        var w = await ArrangeAsync();
        await using var q = await QuartzAsync();
        var trigger = Trigger(q.Jobs);
        Assert.False(trigger.CoalescesCascadePeriods);

        var enqueued = await trigger.RequestSourceCascadeAsync(
            w.Consumer.DocumentId, w.Year, [w.Consumer.PeriodKey.Value], 1, CascadeOrigins.System, CancellationToken.None);
        var jobId = enqueued.JobId!;
        Assert.Equal([w.Consumer.PeriodKey.Value], enqueued.Periods);
        Assert.StartsWith(
            $"{nameof(IRecalculationJob)}~doc{w.Consumer.DocumentId.ToString(CultureInfo.InvariantCulture)}-p{w.Consumer.PeriodKey.Value.ToString(CultureInfo.InvariantCulture)}-dependents~",
            jobId,
            StringComparison.Ordinal);
        Assert.Equal(("Queued", (string?)null, (string?)null), await RowAsync(jobId));
        Assert.True(await PendingAsync(w, w.Consumer));

        await using (var db = Context())
        {
            var store = new JobProgressStore(db);
            await store.StartAsync(jobId, JobListKinds.RecalculationJobCode, new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc), CancellationToken.None);
            Assert.Equal("Running", (await RowAsync(jobId)).State);
            Assert.True(await PendingAsync(w, w.Consumer));

            await store.FinishAsync(jobId, "Succeeded", null, new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        }

        Assert.False(await PendingAsync(w, w.Consumer));
    }

    [Fact]
    public async Task Власний_перерахунок_джерела_у_Quartz_тримає_споживача_а_не_споживача_ні()
    {
        var w = await ArrangeAsync();
        await using var q = await QuartzAsync();

        var jobId = await q.Jobs.EnqueueCoalescedAsync<IRecalculationJob>(
            CalculationTrigger.AutoTargetOf(w.Source.DocumentId, w.Source.PeriodKey),
            new { ProjectId = 0, DocumentId = w.Source.DocumentId, PeriodKey = w.Source.PeriodKey.Value },
            CancellationToken.None);
        try
        {
            Assert.True(await PendingAsync(w, w.Consumer));
            Assert.False(await PendingAsync(w, w.Other));
            Assert.False(await PendingAsync(w, w.Consumer, autoBindings: [])); // зв'язка каскаду з -auto не ставить
        }
        finally
        {
            await q.Jobs.CancelAsync(jobId, CancellationToken.None);
        }

        Assert.False(await PendingAsync(w, w.Consumer));
    }

    [Fact]
    public async Task Задача_впливу_зв_язки_у_Quartz_тримає_споживача()
    {
        var w = await ArrangeAsync();
        await using var q = await QuartzAsync();

        var jobId = await q.Jobs.EnqueueCoalescedAsync<IRegistryImpactRecalculationJob>(
            RegistryImpactRecalculationTarget.ForDirectSourceChange(w.SourceTemplateId, w.Year, 3, null),
            new { SourceTemplateId = w.SourceTemplateId, Year = w.Year, Month = 3 },
            CancellationToken.None);
        try
        {
            Assert.True(await PendingAsync(w, w.Consumer));
            Assert.False(await PendingAsync(w, w.Other));
        }
        finally
        {
            await q.Jobs.CancelAsync(jobId, CancellationToken.None);
        }

        Assert.False(await PendingAsync(w, w.Consumer));
    }

    /// <summary>
    /// F374: the process of a delayed recalculation is gone. Its row is closed at first, and the job is queued again after that, or later when that fails: the
    /// month waits all the time, also the month of a document that reads the recalculated one.
    /// </summary>
    /// <param name="ofSource">The job is for the source document.</param>
    /// <param name="named">Its name says which document; otherwise only its row does.</param>
    /// <remarks>Mutation: the gate reads the live rows only - red; a part without the source documents - its case is red; only the names with the document are looked at - the
    /// cases without it are red.</remarks>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [Trait("Finding", "F374")]
    public async Task A_recalculation_closed_with_its_process_holds_the_month_until_it_is_queued_again(bool ofSource, bool named)
    {
        var w = await ArrangeAsync();
        var document = ofSource ? w.Source : w.Consumer;
        var target = named ? CalculationTrigger.AutoTargetOf(document.DocumentId, document.PeriodKey) : "unnamed";
        var id = $"{nameof(IRecalculationJob)}~{target}~{Guid.NewGuid():N}";
        var now = new DateTime(2026, 12, 30, 8, 0, 0, DateTimeKind.Utc);
        await using var db = Context();
        var store = new QuartzDelayedJobStore(db);
        await new JobProgressStore(db).QueueAsync(id, JobListKinds.RecalculationJobCode, now, CancellationToken.None, documentId: document.DocumentId);
        await store.SaveAsync(id, JobListKinds.RecalculationJobCode, "{}", now, null, now, CancellationToken.None);
        Assert.True(await PendingAsync(w, w.Consumer));

        await new JobProgressStore(db).FinishAsync(id, "Failed", "the application was restarted", now, CancellationToken.None);
        Assert.True(await PendingAsync(w, w.Consumer));
        Assert.False(await PendingAsync(w, w.Other));

        // Queued again: the new job holds the month, and the old row says nothing any more.
        await store.DeleteAsync(id, CancellationToken.None);
        Assert.False(await PendingAsync(w, w.Consumer));
    }

    /// <summary>
    /// The table of the delayed jobs is not nearly empty: a big change leaves hundreds in it. One more waiting recalculation of another document costs the
    /// gate the reading of its stored row, not a search for its job. (Every live job is opened once anyway, some ten pages each, as before the stored rows.)
    /// </summary>
    /// <param name="closed">Their process is gone, and their rows are closed.</param>
    /// <remarks>Mutation: the job of every stored recalculation is sought, as before - some 3,000 pages for a thousand: red.</remarks>
    [Theory]
    [Trait("Finding", "F374")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_thousand_waiting_recalculations_of_others_cost_the_gate_little(bool closed)
    {
        const int count = 1000;
        var w = await ArrangeAsync();
        await using var db = Context();
        await db.PendingDelayedJobs.ExecuteDeleteAsync();
        var state = closed ? "Failed" : "Queued";
        var start = $"{nameof(IRecalculationJob)}~doc{w.Other.DocumentId}-p202601-auto~";
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], DocumentId, CreatedAt, UpdatedAt, StartedAt, HeartbeatAt)
            SELECT TOP ({count}) {start} + REPLACE(LOWER(CONVERT(nvarchar(36), NEWID())), N'-', N''), {JobListKinds.RecalculationJobCode}, {state}, 0, {w.Other.DocumentId}, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME() FROM sys.all_columns;
            """);
        try
        {
            var (before, waits) = await PagesOf.SmallestAsync(db, AskAsync);
            Assert.False(waits);
            Assert.Equal(count, await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO itg.PendingDelayedJob (JobId, JobCode, Payload, DueAt, Revision, CreatedAt)
                SELECT JobId, JobCode, REPLICATE(N'x', 300), SYSUTCDATETIME(), 0, SYSUTCDATETIME()
                  FROM itg.JobProgress WHERE DocumentId = {w.Other.DocumentId} AND JobId LIKE {start + "%"};
                """));
            (var pages, waits) = await PagesOf.SmallestAsync(db, AskAsync);
            Assert.False(waits);
            Assert.True(pages - before < 400, $"{pages - before} pages more for {count} stored recalculations ({before} without them).");
        }
        finally
        {
            await db.PendingDelayedJobs.ExecuteDeleteAsync();
            await db.JobProgresses.Where(p => p.DocumentId == w.Other.DocumentId).ExecuteDeleteAsync();
        }

        Task<bool> AskAsync() => PendingAsync(w, w.Consumer, context: db);
    }

    /// <summary>
    /// F431: the live jobs of other documents are told apart by their id, which the index has: the row of none of them is opened.
    /// </summary>
    /// <remarks>Mutation: without the condition on the id every live job is opened three times, some ten pages each: red.</remarks>
    [Theory]
    [Trait("Finding", "F431")]
    [InlineData("Queued")]
    [InlineData("Running")]
    public async Task Two_thousand_live_jobs_of_others_cost_the_gate_the_pages_of_the_index(string state)
    {
        const int count = 2000;
        var w = await ArrangeAsync();
        await using var db = Context();
        var start = $"{nameof(IRecalculationJob)}~doc{w.Other.DocumentId}-p202601-auto~";
        try
        {
            var (before, waits) = await PagesOf.SmallestAsync(db, AskAsync);
            Assert.False(waits);
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], DocumentId, CreatedAt, UpdatedAt, StartedAt, HeartbeatAt)
                SELECT TOP ({count}) {start} + REPLACE(LOWER(CONVERT(nvarchar(36), NEWID())), N'-', N''), {JobListKinds.RecalculationJobCode}, {state}, 0, {w.Other.DocumentId},
                       SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME()
                  FROM sys.all_columns AS a;
                """);
            (var pages, waits) = await PagesOf.SmallestAsync(db, AskAsync);
            Assert.False(waits);
            Assert.True(pages - before < 400, $"{pages - before} pages more for {count} live jobs of others ({before} without them).");
        }
        finally
        {
            await db.JobProgresses.Where(p => p.DocumentId == w.Other.DocumentId).ExecuteDeleteAsync();
        }

        Task<bool> AskAsync() => PendingAsync(w, w.Consumer, context: db);
    }

    /// <summary>The stored jobs of other kinds, on both sides of the recalculations by name, cost the gate nothing: their payloads are long.</summary>
    /// <remarks>Mutation: the names without a document are not narrowed to recalculations - every page of these rows is read: red.</remarks>
    [Fact]
    [Trait("Finding", "F374")]
    public async Task A_thousand_stored_jobs_of_other_kinds_cost_the_gate_nothing()
    {
        const int count = 1000;
        var w = await ArrangeAsync();
        await using var db = Context();
        await db.PendingDelayedJobs.ExecuteDeleteAsync();
        try
        {
            var (before, _) = await PagesOf.SmallestAsync(db, AskAsync);
            Assert.Equal(count, await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO itg.PendingDelayedJob (JobId, JobCode, Payload, DueAt, Revision, CreatedAt)
                SELECT TOP ({count}) k.Name + N'~other~' + REPLACE(LOWER(CONVERT(nvarchar(36), NEWID())), N'-', N''), N'Ecr.' + k.Name,
                       REPLICATE(N'x', 3000), SYSUTCDATETIME(), 0, SYSUTCDATETIME()
                  FROM sys.all_columns AS c CROSS JOIN (VALUES ({nameof(IFormulaRecalculationJob)}), ({nameof(ISourceEventSyncJob)})) AS k(Name);
                """));
            var (pages, waits) = await PagesOf.SmallestAsync(db, AskAsync);
            Assert.False(waits);
            Assert.True(pages - before < 50, $"{pages - before} pages more for {count} stored jobs of other kinds ({before} without them).");
        }
        finally
        {
            await db.PendingDelayedJobs.ExecuteDeleteAsync();
        }

        Task<bool> AskAsync() => PendingAsync(w, w.Consumer, context: db);
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private sealed record World(TestDocument Consumer, TestDocument Other, TestDocument Source, int EdgeKey, int ConsumerTemplateId, int SourceTemplateId, int Year);

    private sealed class QuartzHost(QuartzJobScheduler jobs, IScheduler scheduler, EcrDbContext db) : IAsyncDisposable
    {
        public QuartzJobScheduler Jobs { get; } = jobs;

        public async ValueTask DisposeAsync()
        {
            await scheduler.Shutdown(waitForJobsToComplete: false);
            await db.DisposeAsync();
        }
    }

    private async Task<QuartzHost> QuartzAsync()
    {
        // ⚠ Не запущений: задача лишається тією, що чекає (Queued), — як у вікні до старту.
        var factory = new StdSchedulerFactory(new NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = $"ecr-f5-quartz-{Guid.NewGuid():N}",
            ["quartz.threadPool.threadCount"] = "1",
        });
        var scheduler = await factory.GetScheduler();
        var db = Context();
        return new QuartzHost(new QuartzJobScheduler(factory, new JobProgressStore(db), new SystemClock()), scheduler, db);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static CalculationTrigger Trigger(IBackgroundJobScheduler jobs)
    {
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStateAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(PeriodState.Open);
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<ApprovalState>());
        var documents = Substitute.For<IDocumentStore>();
        documents.GetIncludedSheetIdsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<int>());
        var sheetCopies = Substitute.For<IDocumentSheetCopyStore>();
        sheetCopies.ListGroupsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<SheetCopyGroupInfo>());
        return new CalculationTrigger(jobs, periods, workflow, documents, sheetCopies);
    }

    private async Task<World> ArrangeAsync()
    {
        var consumer = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(consumer.PeriodKey.Value);
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(consumer.PeriodKey.Value);
        var sourceTemplate = await TemplateOfAsync(source);
        return new World(
            consumer, other, source, -sourceTemplate, await TemplateOfAsync(consumer), sourceTemplate,
            consumer.PeriodKey.Value / 100);
    }

    private async Task<bool> PendingAsync(World w, TestDocument document, IReadOnlyCollection<int>? autoBindings = null, EcrDbContext? context = null)
    {
        var graph = Substitute.For<IDependencyGraphProvider>();
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns(new DependencyGraphSnapshot(
            "f5q", [], [],
            [new TemplateDependency(w.SourceTemplateId, w.ConsumerTemplateId, new PeriodScope(PeriodScopeKind.Year, 0), true, false)],
            [], [], []));

        await using var own = Context();
        var db = context ?? own;
        var bindings = autoBindings ?? [w.EdgeKey];
        var gate = new SourceCascadePendingGate(db, gateCache: null, graph)
        {
            AutoBindingsProbe = _ => Task.FromResult(bindings),
            // ✎ Огляд b11 №3: справжнє джерело зв'язки за рік — документ-джерело світу (вибір документа року).
            ChosenSourcesProbe = (_, _) => Task.FromResult<IReadOnlyDictionary<(int Binding, int Year), long>>(
                new Dictionary<(int Binding, int Year), long> { [(w.EdgeKey, w.Year)] = w.Source.DocumentId }),
        };
        return await gate.IsPendingAsync(document.DocumentId, document.PeriodKey.Value, CancellationToken.None);
    }

    private async Task<(string State, string? TargetKey, string? Payload)> RowAsync(string jobId)
    {
        await using var db = Context();
        var row = await db.JobProgresses.AsNoTracking().SingleAsync(p => p.JobId == jobId);
        return (row.State, row.TargetKey, row.Payload);
    }

    private async Task<int> TemplateOfAsync(TestDocument document)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(d.TemplateId, v.TemplateId)
              FROM doc.Document AS d
              LEFT JOIN cfg.TemplateVersion AS v ON v.Id = CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, @period) ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, @period) END
             WHERE d.Id = @doc;
            """;
        command.Parameters.AddWithValue("@doc", document.DocumentId);
        command.Parameters.AddWithValue("@period", document.PeriodKey.Value);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
