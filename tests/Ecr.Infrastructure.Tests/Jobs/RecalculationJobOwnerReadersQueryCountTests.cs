// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobOwnerReadersQueryCountTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ recalc-perf (AC-4 fx-live-b64-meds): план кнопки «Перерахувати» річного документа (<c>ChangedMonthsAsync</c>, гілка 5 —
/// читачі місяця-власника) робить СТАЛЕ число SQL-запитів, хоч би скільки було місяців-власників і рядків.
/// </summary>
/// <remarks>
/// <para>
/// На копії live b88 (doc 96, 11 відкритих місяців) гілка 5 питала читачів кожного власника окремо, і кожен виклик заново
/// вантажив структуру версії шаблону (таблиці з усіма колонками, читачі, ребра, прив'язки, поля скриптів, псевдоніми, екземпляри):
/// 11 разів ~0,6 с — частина ~30 с першого кроку ланцюжка. Тепер метадані — раз на версію шаблону за виконання задачі.
/// </para>
/// <para>
/// Число запитів міряється перехоплювачем на контексті задачі, лише на виклику плану. Кількість відкритих місяців-кандидатів —
/// 4 і 7: двійковий пошук гілки (4) робить однакову кількість кроків (3) для 4–7 місяців, тож різниця може дати лише гілка 5.
/// </para>
/// <para>
/// AC-U: два різні шаблони, створені в тесті, — читач таблиці псевдонімом (<c>calc.MethodologyReadTable</c>) і читач власної
/// таблиці за полем іншого місяця (<c>calc.MethodologyReadField</c>, D-568), з 1 і 12 рядками.
/// </para>
/// <para>
/// МУТАЦІЯ (локально, не комітиться): у <c>OwnerReaderMetadataAsync</c> не брати кеш (завжди
/// <c>LoadOwnerReaderMetadataAsync</c>) — тест червоний: 7 власників дають більше запитів, ніж 4.
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "AC-4-recalc-perf")]
public sealed class RecalculationJobOwnerReadersQueryCountTests(SqlServerFixture sql)
{
    private const int Year = 2098;
    private static readonly DateTime Now = new(2026, 11, 22, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>Годинник прогонів і плану — у майбутньому: гілки входів (правки після прогону) нічого не бачать.</summary>
    private static readonly DateTime At = new(2098, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task План_кнопки_року_робить_стале_число_запитів_незалежно_від_місяців_власників_і_рядків(bool aliasReader)
    {
        var few = await PlanQueriesAsync(months: 5, rows: 1, aliasReader);
        var many = await PlanQueriesAsync(months: 8, rows: 1, aliasReader);
        var manyRows = await PlanQueriesAsync(months: 8, rows: 12, aliasReader);

        // Гілка 5 справді питала читачів (інакше рівність нічого не доводить): кожен ранній місяць — у плані.
        Assert.Equal(Enumerable.Range(1, 4).Select(Period), few.Flagged);
        Assert.Equal(Enumerable.Range(1, 7).Select(Period), many.Flagged);

        Assert.Equal(few.Queries, many.Queries);
        Assert.Equal(many.Queries, manyRows.Queries);
        Assert.Equal(1, many.MetadataLoads);
    }

    /// <summary>
    /// ✎ Огляд #1337 (AC-R1): кеш метаданих не змінює ВІДПОВІДІ — періоди-читачі кожного власника на одній задачі (кеш спільний
    /// для всіх власників, як у гілці 5 плану) ті самі, що на свіжій задачі для кожного власника (старий шлях: повне завантаження
    /// на виклик).
    /// </summary>
    /// <remarks>Мутація: у <c>OwnerReaderInstancesAsync</c> кешувати кандидатів першого власника — червоний.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Читачі_кожного_власника_ті_самі_що_без_кешу(bool aliasReader)
    {
        const int months = 6;
        var world = await ArrangeAsync(months, rows: 2, aliasReader);

        await using var shared = world.Builder.CreateContext();
        var cachedJob = Job(shared);
        var any = false;
        for (var owner = 1; owner <= months; owner++)
        {
            var cached = await cachedJob.ReaderPeriodsByYearAsync(world.Doc.DocumentId, [Period(owner)], CancellationToken.None);

            await using var fresh = world.Builder.CreateContext();
            var uncached = await Job(fresh).ReaderPeriodsByYearAsync(world.Doc.DocumentId, [Period(owner)], CancellationToken.None);

            Assert.Equal(uncached.Order(), cached.Order());
            Assert.DoesNotContain(Period(owner), cached);
            any |= cached.Count > 0;
        }

        Assert.True(any);
        Assert.Equal(1, cachedJob.OwnerReaderMetadataLoads);
    }

    /// <summary>
    /// PR4 (Q1): the tables of a template version are read once per version + revision for ALL executions sharing the
    /// process cache; a published change (invalidation) reads them again. MUTATION: drop the cache branch in
    /// <c>VersionTablesAsync</c> — the second execution reads again (red).
    /// </summary>
    [Fact]
    public async Task PR4_таблиці_версії_читаються_раз_на_версію_для_всіх_виконань_і_знову_після_зміни()
    {
        var world = await ArrangeAsync(months: 4, rows: 2, aliasReader: false);
        var memory = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        await using var cacheDb = world.Builder.CreateContext();
        var cache = new Ecr.Infrastructure.Caching.MetadataCache(memory, cacheDb);

        async Task<(IReadOnlyCollection<int> Readers, int Loads)> RunAsync(IMetadataCache? metadata)
        {
            await using var db = world.Builder.CreateContext();
            var job = Job(db, metadata);
            var readers = await job.ReaderPeriodsByYearAsync(world.Doc.DocumentId, [Period(1)], CancellationToken.None);
            return (readers, job.VersionTablesLoads);
        }

        var uncached = await RunAsync(null);
        var first = await RunAsync(cache);
        var second = await RunAsync(cache);
        await cache.InvalidateAsync(world.Doc.TemplateVersionId, CancellationToken.None);
        var afterChange = await RunAsync(cache);

        Assert.NotEmpty(uncached.Readers);
        Assert.Equal(uncached.Readers.Order(), first.Readers.Order());
        Assert.Equal(uncached.Readers.Order(), second.Readers.Order());
        Assert.Equal(uncached.Readers.Order(), afterChange.Readers.Order());
        Assert.Equal((1, 0, 1), (first.Loads, second.Loads, afterChange.Loads));
    }

    private async Task<(int Queries, IReadOnlyList<int> Flagged, int MetadataLoads)> PlanQueriesAsync(
        int months, int rows, bool aliasReader)
    {
        var world = await ArrangeAsync(months, rows, aliasReader);
        for (var month = 1; month <= months; month++)
        {
            await using var run = world.Builder.CreateContext();
            await Job(run).ExecuteAsync(
                new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, Period(month), TriggeredByUserId: 7),
                new NoOpProgress(),
                CancellationToken.None);
        }

        var counter = new CommandCounter();
        await using var db = sql.CreateContext(counter);
        var job = Job(db);
        var press = new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7)
        {
            Year = Year,
            SkipUnchanged = true,
        };
        int[] open = [.. Enumerable.Range(1, months).Select(Period)];
        int[] candidates = [.. open.Take(months - 1)];

        counter.Reset();
        var flagged = await job.ChangedMonthsAsync(press, candidates, open, [], CancellationToken.None);
        return (counter.Count, [.. flagged.Order()], job.OwnerReaderMetadataLoads);
    }

    private static RecalculationJob Job(EcrDbContext db, IMetadataCache? metadata = null)
    {
        var clock = new TestClock(At);
        var registry = Substitute.For<ITemplateLayoutRegistry>();
        registry.HasAny.Returns(true);
        registry.IsYearVersion(Arg.Any<int>()).Returns(true);
        registry.IsYearSheet(Arg.Any<int>()).Returns(true);

        return new RecalculationJob(
            db,
            new Runner(),
            RunHandler(db, clock),
            FormulaService(),
            clock,
            jobs: Substitute.For<IBackgroundJobScheduler>(),
            audit: new AuditWriter(db),
            monthRouter: new MonthColumnRouter(db, Substitute.For<IConfiguration>(), registry),
            metadataCache: metadata)
        {
            CompletionBusyDelay = TimeSpan.Zero,
        };
    }

    /// <summary>
    /// Документ річної розкладки з <paramref name="months"/> відкритими місяцями: місячні колонки — <c>Formula</c>, звичайна —
    /// <c>Calculated</c> (вихід методології-читача).
    /// </summary>
    private async Task<World> ArrangeAsync(int months, int rows, bool aliasReader)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 1, rowCount: rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        for (var month = 2; month <= months; month++)
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Period(month)));
        }

        await using var db = builder.CreateContext();
        for (var month = 1; month <= months; month++)
        {
            var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Period(month));
            period.AdvanceTo(PeriodState.Open, Now);
        }

        var field = "Q" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var monthColumns = doc.MonthColumnDefIds.ToList();
        await db.ColumnDefs.Where(c => monthColumns.Contains(c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Formula));
        foreach (var column in await db.ColumnDefs.AsNoTracking().Where(c => monthColumns.Contains(c.Id)).ToListAsync())
        {
            var code = $"{field}_M{column.MonthNumber!.Value:00}";
            await db.ColumnDefs.Where(c => c.Id == column.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Code, code));
        }

        var output = doc.ColumnDefIds.First(id => !monthColumns.Contains(id));
        await db.ColumnDefs.Where(c => c.Id == output)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Calculated));
        await db.SaveChangesAsync();

        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId);
        var methodology = new Methodology(EcrCode.Create("QRC_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()), Name("reader"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetScript($"rows from T1; var a = row.{field}[period.Month]; output Z : t = a;", [1]);
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        if (aliasReader)
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, table.Code));
        }
        else
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, field, otherMonths: true));
        }

        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, output, methodology.Id, "Z", "{}"));
        await db.SaveChangesAsync();

        return new World(builder, doc);
    }

    private static RunCalculationHandler RunHandler(EcrDbContext db, TestClock clock)
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            clock);

    private static Ecr.Application.Recalculation.RecalculationService FormulaService()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            new TestClock(Now),
            Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
    }

    private static int Period(int month) => (Year * 100) + month;

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc);

    /// <summary>Фейк оркестратора: нічого не рахує.</summary>
    private sealed class Runner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }

    private sealed class NoOpProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Лічильник SQL-команд контексту задачі.</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public void Reset() => Interlocked.Exchange(ref count, 0);

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
