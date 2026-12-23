// tests/Ecr.Infrastructure.Tests/Jobs/SourceDocumentFanOutTests.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// B179 L2: батьківська задача виду <c>SourceDocumentChanged</c> (<see cref="RegistryImpactRecalculationJob"/>) — споживачі
/// з ГРАФА залежностей (формула шаблону читає довідник зв'язки), а не з актуальних результатів; документи × періоди за
/// обсягом ребра; ланцюжок джерел у порядку з ланкою; стеля 8; цикл не перетинається. Замінює
/// <c>RegistryImpactBoundConsumersTests</c> (N3: ручний перелік споживачів зв'язки + результати методологій).
/// </summary>
/// <remarks>Справжні SQL, граф, сховище й тригер; періоди 2099xx.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Directive", "B179")]
public sealed class SourceDocumentFanOutTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const int Month = 10;

    private static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Обсяг «місяць»: лише період-власник місяця зміни, у кожного документа-споживача — і в того, що не має жодного
    /// результату; затверджений аркуш пропущено, поданий — поставлено; чужий шаблон — ні (закритий період — окремий тест).
    /// </summary>
    /// <remarks>
    /// Мутації: ігнорувати обсяг (завжди рік: <c>onlyMonth</c> = <c>null</c>) — червоний (9 і 11 поставлено); брати
    /// споживачів з результатів (<c>ListImpactedForYearAsync</c>) замість графа — червоний (жодного).
    /// </remarks>
    [Fact]
    public async Task Обсяг_місяць_ставить_лише_місяць_зміни_кожного_споживача_без_результату()
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = world.Link();
        var (_, otherCode) = world.Link();
        var source = await world.DocumentAsync([Month]);
        var consumer = await world.DocumentAsync([9, Month, 11], code);
        var submitted = await world.DocumentAsync([Month], code);
        var approved = await world.DocumentAsync([Month], code);
        var stranger = await world.DocumentAsync([Month], otherCode);
        await world.SetSheetAsync(submitted, Month, DocumentStatus.Submitted);
        await world.SetSheetAsync(approved, Month, DocumentStatus.Approved);
        var bindingId = await world.BindingAsync(source.TemplateId, registryId);

        var queued = await RunAsync(Request(bindingId, Month, hop: 0));

        Assert.Equal(
            new[]
            {
                SourceDependencyWorld.DependentsTarget(consumer, Month),
                SourceDependencyWorld.DependentsTarget(submitted, Month),
            }.Order(StringComparer.Ordinal),
            queued.Keys.Order(StringComparer.Ordinal));
        Assert.All(queued.Values, payload => Assert.Contains("\"sourceHop\":1", payload, StringComparison.Ordinal));
        Assert.DoesNotContain(SourceDependencyWorld.DependentsTarget(stranger, Month), queued.Keys);
    }

    /// <summary>
    /// ✎ B179 L2 (перенесено з N4-тесту <c>RegistryImpactBoundConsumersTests</c>, метод якого прибрано): споживач без
    /// результату в періоді Grace ставиться так само, як в Open.
    /// </summary>
    /// <remarks>Мутація: фільтр <c>Open || Grace</c> → лише <c>Open</c> у <c>ListTemplateConsumersAsync</c> — червоний.</remarks>
    [Fact]
    public async Task Споживач_без_результату_в_періоді_Grace_ставиться()
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = world.Link();
        var source = await world.DocumentAsync([Month]);
        var grace = await world.DocumentAsync([Month], code);
        var bindingId = await world.BindingAsync(source.TemplateId, registryId);
        await world.GraceAsync(grace, Month);

        var queued = await RunAsync(Request(bindingId, Month, hop: 0));

        Assert.Contains(SourceDependencyWorld.DependentsTarget(grace, Month), queued.Keys);
    }

    /// <summary>
    /// ✎ F13 batch-1118-8 (c), семантика B63/B79 названим тестом: затверджений аркуш споживача пропускається (не
    /// ставиться), поданий — ставиться (позначку «перераховано після подання» ставить сам перерахунок лише за зміни
    /// чисел, B79 — тут перевіряється постановка).
    /// </summary>
    /// <remarks>Мутація: у <c>CalculationTrigger.RequestDependentsAsync</c> не пропускати затверджені — червоний.</remarks>
    [Fact]
    public async Task Затверджений_аркуш_споживача_пропускається_поданий_ставиться()
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = world.Link();
        var source = await world.DocumentAsync([Month]);
        var approved = await world.DocumentAsync([Month], code);
        var submitted = await world.DocumentAsync([Month], code);
        await world.SetSheetAsync(approved, Month, DocumentStatus.Approved);
        await world.SetSheetAsync(submitted, Month, DocumentStatus.Submitted);
        var bindingId = await world.BindingAsync(source.TemplateId, registryId);

        var queued = await RunAsync(Request(bindingId, Month, hop: 0));

        Assert.DoesNotContain(SourceDependencyWorld.DependentsTarget(approved, Month), queued.Keys);
        Assert.Contains(SourceDependencyWorld.DependentsTarget(submitted, Month), queued.Keys);
    }

    /// <summary>
    /// fx-cascade-skips-closed-months: a dependent month closed for input is recalculated while the project window is open
    /// (submitted too), an approved one never, and after the end of the window none of them - in both queue modes.
    /// </summary>
    /// <remarks>Mutation: a filter of period states in <c>ListTemplateConsumersRoutedAsync</c> - red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_closed_month_is_recalculated_while_the_project_window_is_open(bool databaseQueue)
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = world.Link();
        var source = await world.DocumentAsync([Month]);
        var closed = await world.DocumentAsync([Month], code);
        var submitted = await world.DocumentAsync([Month], code);
        var approved = await world.DocumentAsync([Month], code);
        await world.SetSheetAsync(submitted, Month, DocumentStatus.Submitted);
        await world.SetSheetAsync(approved, Month, DocumentStatus.Approved);
        var bindingId = await world.BindingAsync(source.TemplateId, registryId);

        // The periods belong to the project (the consumers are in the project of the source): closed after they joined it.
        await world.CloseAsync(closed, Month);

        // The project is a draft: it has no window, a closed month is refused.
        Assert.Empty(await QueuedAsync());

        await ActivateAsync(closed);
        Assert.Equal(new[] { closed.DocumentId, submitted.DocumentId }.Order(), await QueuedAsync());

        async Task<IReadOnlyList<long>> QueuedAsync()
        {
            var request = Request(bindingId, Month, hop: 0);
            if (!databaseQueue)
            {
                var targets = await RunAsync(request);
                return [.. new[] { closed, submitted, approved }
                    .Where(d => targets.ContainsKey(SourceDependencyWorld.DependentsTarget(d, Month)))
                    .Select(d => d.DocumentId)
                    .Order()];
            }

            await using (var host = NewHost())
            {
                await Job(host.Db, Scheduler(host)).ExecuteAsync(request, Substitute.For<IJobProgress>(), CancellationToken.None);
            }

            var found = new List<long>();
            foreach (var document in new[] { closed, submitted, approved })
            {
                if ((await RecalculationRowsAsync(document)).Count > 0)
                {
                    found.Add(document.DocumentId);
                }
            }

            return [.. found.Order()];
        }
    }

    /// <summary>
    /// Two source templates in one project: a change of each recalculates the closed month of its own consumers and of the document that
    /// reads both, not of the other source's consumers.
    /// </summary>
    [Fact]
    public async Task Each_of_two_sources_in_a_project_moves_the_closed_month_of_its_own_consumers()
    {
        var world = new SourceDependencyWorld(Sql);
        var (firstLink, firstCode) = world.Link();
        var (secondLink, secondCode) = world.Link();
        var firstSource = await world.DocumentAsync([Month]);
        var secondSource = await world.DocumentAsync([Month]);
        await SourceDependencyWorld.MoveAsync(Sql, secondSource.DocumentId, firstSource.ProjectId);
        var firstReader = await world.DocumentAsync([Month], firstCode);
        var secondReader = await world.DocumentAsync([Month], secondCode);
        var both = await world.DocumentAsync([Month], firstCode);
        await using (var db = Sql.CreateContext())
        {
            var code = await db.Templates.Where(t => t.Id == secondSource.TemplateId).Select(t => t.Code).SingleAsync();
            var formula = new FormulaDef(
                both.TableDefId, FormulaScope.Column, $"DOCVALUE('{code}', 'FG_Internal', 'Density20')", ExpressionDialect.Template);
            formula.AssignColumn(both.ColumnDefIds[2]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
        }

        var first = await world.BindingAsync(firstSource.TemplateId, firstLink);
        var second = await world.BindingAsync(secondSource.TemplateId, secondLink);
        await world.CloseAsync(both, Month);
        await ActivateAsync(both);

        Assert.Equal(Targets(firstReader, both), (await RunAsync(Request(first, Month, hop: 0))).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Targets(secondReader, both), (await RunAsync(Request(second, Month, hop: 0))).Keys.Order(StringComparer.Ordinal));

        static IEnumerable<string> Targets(params TestDocument[] documents)
            => documents.Select(d => SourceDependencyWorld.DependentsTarget(d, Month)).Order(StringComparer.Ordinal);
    }

    /// <summary>
    /// Review L1 of #1516: closed months of a project whose window has ended are left out before the trigger, which would read four
    /// times per document and year only to refuse them; a month reopened for the document stays.
    /// </summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task Closed_months_after_the_end_of_the_window_are_left_out_first(bool windowEnded, bool reopened, bool asked)
    {
        var world = new SourceDependencyWorld(Sql);
        var closed = await world.DocumentAsync([Month]);
        await world.CloseAsync(closed, Month);
        await ActivateAsync(closed);
        var now = windowEnded ? Now.AddYears(100) : Now;
        var period = SourceDependencyWorld.Period(Month);
        await using var db = Sql.CreateContext();
        if (reopened)
        {
            db.DocumentPeriodReopens.Add(Ecr.Domain.Entities.Documents.DocumentPeriodReopen.Open(
                closed.DocumentId, period, now.AddDays(1), "test", 1, now));
            await db.SaveChangesAsync();
        }

        var clock = new TestClock(now);
        var rows = await new RegistryImpactStore(db, new PeriodStore(db, clock), clock).ListTemplateConsumersAsync(
            [closed.TemplateId], int.MinValue, int.MaxValue, null, CancellationToken.None);

        Assert.Equal(asked, rows.Any(r => r.DocumentId == closed.DocumentId));
    }

    /// <summary>
    /// After the end of the window a month reopened for ONE document of the project brings back that document only, not the other
    /// documents of the same template with the same closed month.
    /// </summary>
    [Fact]
    public async Task A_month_reopened_for_one_document_does_not_bring_back_its_neighbours()
    {
        var world = new SourceDependencyWorld(Sql);
        var reopened = await world.DocumentAsync([Month]);
        await world.CloseAsync(reopened, Month);
        await ActivateAsync(reopened);
        var now = Now.AddYears(100);
        var period = SourceDependencyWorld.Period(Month);
        await using var db = Sql.CreateContext();

        // A neighbour of the same project and template with the same month.
        var own = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == reopened.DocumentId);
        var neighbour = new Ecr.Domain.Entities.Documents.Document(
            own.ProjectId, $"NB{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}", 1, Now, own.TemplateId);
        db.Documents.Add(neighbour);
        await db.SaveChangesAsync();
        var instance = await new BulkCellLoader(Sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new Ecr.Domain.Entities.Documents.TableInstance(
            new Ecr.Domain.ValueObjects.PeriodKey(period), instance, neighbour.Id, reopened.TableDefId, Now));
        db.DocumentPeriodReopens.Add(Ecr.Domain.Entities.Documents.DocumentPeriodReopen.Open(
            reopened.DocumentId, period, now.AddDays(1), "test", 1, now));
        await db.SaveChangesAsync();

        async Task<long[]> AskedAsync(DateTime at)
        {
            var clock = new TestClock(at);
            var rows = await new RegistryImpactStore(db, new PeriodStore(db, clock), clock)
                .ListTemplateConsumersAsync([reopened.TemplateId], period, period, null, CancellationToken.None);
            return [.. rows.Select(r => r.DocumentId).Order()];
        }

        Assert.Equal([reopened.DocumentId, neighbour.Id], await AskedAsync(Now)); // the window is open: both
        Assert.Equal([reopened.DocumentId], await AskedAsync(now)); // it has ended: only the reopened one
    }

    /// <summary>The project of the document has a window: active, its year has not ended.</summary>
    private async Task ActivateAsync(TestDocument document)
    {
        await using var db = Sql.CreateContext();
        var projectId = await db.Documents.Where(d => d.Id == document.DocumentId).Select(d => d.ProjectId).SingleAsync();
        await db.Projects.Where(p => p.Id == projectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.Active));
    }

    /// <summary>Зміна за весь рік (видалення, перемикання стану — без місяця): усі відкриті періоди року споживача.</summary>
    [Fact]
    public async Task Без_місяця_ставиться_увесь_рік_споживача()
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = world.Link();
        var source = await world.DocumentAsync([Month]);
        var consumer = await world.DocumentAsync([9, Month, 11], code);
        var bindingId = await world.BindingAsync(source.TemplateId, registryId);

        var queued = await RunAsync(Request(bindingId, month: null, hop: 0));

        Assert.Equal(
            new[] { 9, Month, 11 }.Select(m => SourceDependencyWorld.DependentsTarget(consumer, m)).Order(StringComparer.Ordinal),
            queued.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>Стеля ланцюжка в задачі: ланка 8 — нічого, навіть зі споживачем.</summary>
    /// <remarks>Мутація: прибрати перевірку <c>request.Hop &gt;= MaxHops</c> у задачі — червоний.</remarks>
    [Fact]
    public async Task Ланка_на_стелі_задача_нічого_не_ставить()
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = world.Link();
        var source = await world.DocumentAsync([Month]);
        await world.DocumentAsync([Month], code);
        var bindingId = await world.BindingAsync(source.TemplateId, registryId);

        Assert.Empty(await RunAsync(Request(bindingId, Month, RegistryImpactRecalculationRequest.MaxHops)));
        Assert.Single(await RunAsync(Request(bindingId, Month, RegistryImpactRecalculationRequest.MaxHops - 1)));
    }

    /// <summary>Цикл через зв'язку (шаблон-джерело читає власний довідник): споживач у циклі не ставиться.</summary>
    /// <remarks>Мутація: прибрати пропуск споживача з компоненти циклу — червоний.</remarks>
    [Fact]
    public async Task Споживач_у_циклі_з_джерелом_не_ставиться()
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = world.Link();
        var source = await world.DocumentAsync([Month], code);
        var consumer = await world.DocumentAsync([Month], code);
        var bindingId = await world.BindingAsync(source.TemplateId, registryId);

        var queued = await RunAsync(Request(bindingId, Month, hop: 0));

        Assert.Equal([SourceDependencyWorld.DependentsTarget(consumer, Month)], queued.Keys);
    }

    /// <summary>
    /// Ланцюжок S → A → B у порядку: B ставиться лише після успіху перерахунку A (хук з ланкою 1), з ланкою 2.
    /// </summary>
    [Fact]
    public async Task Ланцюжок_трьох_рівнів_іде_по_порядку_з_ланками()
    {
        var world = new SourceDependencyWorld(Sql);
        var (r1, code1) = world.Link();
        var (r2, code2) = world.Link();
        var s = await world.DocumentAsync([Month]);
        var a = await world.DocumentAsync([Month], code1);
        var b = await world.DocumentAsync([Month], code2);
        var b1 = await world.BindingAsync(s.TemplateId, r1);
        var b2 = await world.BindingAsync(a.TemplateId, r2);

        // Рівень 0: правка S.
        await HookAsync(s, hop: 0);
        await RunQueuedParentAsync(b1);
        var toA = Assert.Single(await RecalculationRowsAsync(a));
        Assert.Contains("\"sourceHop\":1", toA.Payload, StringComparison.Ordinal);
        Assert.Empty(await RecalculationRowsAsync(b));

        // Рівень 1: перерахунок A завершився (хук із ланкою з payload) — і лише тепер B.
        await HookAsync(a, hop: 1);
        await RunQueuedParentAsync(b2);
        var toB = Assert.Single(await RecalculationRowsAsync(b));
        Assert.Contains("\"sourceHop\":2", toB.Payload, StringComparison.Ordinal);
    }

    private static RegistryImpactRecalculationRequest Request(int bindingId, int? month, int hop)
        => new(0, [], "B179 test", SourceDependencyWorld.Year, month, hop, SourceTemplateId: bindingId);

    /// <summary>Виконує задачу на справжньому сховищі, графі й тригері; повертає ціль → payload поставлених перерахунків.</summary>
    private async Task<Dictionary<string, string>> RunAsync(RegistryImpactRecalculationRequest request)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var queued = new Dictionary<string, string>(StringComparer.Ordinal);
        jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(call =>
            {
                queued[call.ArgAt<string>(0)] = JsonSerializer.Serialize(call.ArgAt<object?>(1), JsonSerializerOptions.Web);
                return "recalc";
            });

        // ✎ PSS-07 (D-561): залежні — каскад, ставляться відкладеною постановкою; той самий облік.
        jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(call =>
            {
                queued[call.ArgAt<string>(0)] = JsonSerializer.Serialize(call.ArgAt<object?>(1), JsonSerializerOptions.Web);
                return "recalc";
            });

        await using var db = Sql.CreateContext();
        await Job(db, jobs).ExecuteAsync(request, Substitute.For<IJobProgress>(), CancellationToken.None);
        return queued;
    }

    private static RegistryImpactRecalculationJob Job(EcrDbContext db, IBackgroundJobScheduler jobs)
        => new(
            new RegistryImpactStore(db),
            new CalculationTrigger(jobs, new PeriodStore(db, new TestClock(Now)), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db)),
            graph: SourceDependencyWorld.Graph(db));

    private async Task HookAsync(TestDocument document, int hop)
    {
        await using var host = NewHost();
        await new SourceDocumentChangeHook(host.Db, Scheduler(host))
            .OnSucceededAsync(
                new Dictionary<long, int[]> { [document.DocumentId] = [SourceDependencyWorld.Period(Month)] }, hop, CancellationToken.None);
    }

    private async Task RunQueuedParentAsync(int bindingId)
    {
        var target = $"{nameof(IRegistryImpactRecalculationJob)}~{RegistryImpactRecalculationTarget.ForDirectSourceChange(bindingId, SourceDependencyWorld.Year, Month, SourceDependencyWorld.ProjectOf(bindingId))}";
        await using var host = NewHost();
        var row = await host.Db.JobProgresses.AsNoTracking().SingleAsync(p => p.TargetKey == target && p.State == "Queued");
        await Job(host.Db, Scheduler(host)).ExecuteAsync(row.Payload, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    private async Task<List<JobProgress>> RecalculationRowsAsync(TestDocument document)
    {
        var prefix = $"{nameof(IRecalculationJob)}~doc{document.DocumentId}-";
        await using var db = Sql.CreateContext();
        return await db.JobProgresses.AsNoTracking().Where(p => p.TargetKey!.StartsWith(prefix)).ToListAsync();
    }

    private static DbBackgroundJobScheduler Scheduler(Host host)
        => new(
            host.Queue,
            new QuartzJobScheduler(null, new JobProgressStore(host.Db), new SystemClock()),
            new JobQueueSignal());
}
