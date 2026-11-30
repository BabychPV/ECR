// tests/Ecr.Calculations.Tests/MethodologyPhasePrefetchSqlTests.cs
using System.Data.Common;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// calc-speedup-2 (P3a, DESIGN B3): фаза методологій читає зрізи екземплярів прив'язок ОДНИМ пакетом, тож комірки
/// власників таблиць «місяці в колонках» (<see cref="MonthRoutedCellStore.OwnerCellsQuery"/>) — один запит на документ
/// за виклик, а не по запиту на кожен екземпляр (doc 96: 398 таких запитів за прогін, 34 с із 132 с SQL).
/// </summary>
/// <remarks>
/// Склад — справжні <see cref="MonthRoutedCellStore"/> над <see cref="NormalizedCellStore"/>, <see cref="RowStore"/>,
/// <see cref="MethodologyStore"/> на власній базі <c>EcrTest_*</c>; прогін — через <see cref="CalculationOrchestrator"/>
/// з паралельними гілками й scope на гілку, як у задачі перерахунку. Світ — як у <c>MonthRoutedCellStoreTests</c>:
/// перегляд 202610, M11 = 11 у власнику 202611, на кожну таблицю — своя методологія <c>tons = @M11 * 2</c>.
/// </remarks>
[Collection("SqlServer")]
public sealed class MethodologyPhasePrefetchSqlTests(SqlServerFixture sql) : IDisposable
{
    private const int Year = 2026;
    private const int ViewMonth = 10;
    private static readonly DateTime Now = new(2026, 10, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    public void Dispose() => _memory.Dispose();

    /// <summary>
    /// Стеля: 3 і 8 таблиць «місяці в колонках» — ОДНАКОВО 2 SQL-запити комірок власників (порції 4 + решта) на виклик, і
    /// числа з власника справді дійшли до методологій.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація, що валить тест: прибрати виклик <c>PrefetchSlicesAsync</c> у
    /// <c>CalculationOrchestrator.RunAsync</c> — кожна прив'язка читає свій зріз сама, і запитів власників стає 5 і 10.
    /// ✎ AC-5: до кожного набору — ще 2 прив'язані таблиці БЕЗ жодної комірки (у doc 96 таких 24 на період); пакет їх
    /// не повертає, і без їхнього порожнього зрізу в кеші кожна читалась поодинці — +2 запити власників.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Запитів_комірок_власників_два_на_виклик_незалежно_від_числа_таблиць()
    {
        foreach (var tables in (int[])[3, 8])
        {
            var world = await ArrangeAsync(tables, emptyTables: 2);
            await using var stand = NewStand(world);

            var values = await stand.RunAsync(calculationRunId: 1);

            Assert.Equal(tables, values.Count);
            Assert.All(values, v => Assert.Equal(22m, v));
            Assert.True(
                stand.OwnerQueries == 2,
                $"{tables} + 2 порожні: запитів комірок власників {stand.OwnerQueries}, стеля 2 (порції 4 + решта), а не за екземплярами.");
        }
    }

    /// <summary>
    /// Свіжість: другий виклик ТОГО САМОГО прогону після запису в <c>doc.CellValue</c> (як формули наступного періоду
    /// між викликами задачі) бачить нове значення власника, а не прочитане першим викликом.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація, що валить тест: тримати кеш фази не на виклик, а на прогін (поле оркестратора за
    /// <c>calculationRunId</c>, як <c>_registries</c>) — другий виклик віддає 22 замість 100.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Другий_виклик_прогону_після_запису_бачить_нове_значення_власника()
    {
        var world = await ArrangeAsync(2);
        await using var stand = NewStand(world);

        var first = await stand.RunAsync(calculationRunId: 7);
        Assert.Equal([22m, 22m], first);

        await using (var db = _builder.CreateContext())
        {
            foreach (var table in world.Tables)
            {
                var updated = await db.CellValues
                    .Where(c => c.PeriodKeyValue == (Year * 100) + 11 && c.ColumnDefId == table.MonthColumnDefIds[10])
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.ValueNumeric, 50m));
                Assert.Equal(1, updated);
            }
        }

        var second = await stand.RunAsync(calculationRunId: 7);
        Assert.Equal([100m, 100m], second);
        Assert.Equal(2, stand.OwnerQueries);   // по одному на кожен виклик — і не більше
    }

    /// <summary>
    /// ✎ AC-7: у сховищі scope ЗАДАЧІ відкрита сесія власників (<c>RecalculationSharedLoad</c>), і її кеш наповнено ДО
    /// запису. Фаза методологій бачить значення ПІСЛЯ запису: пакет читає у власному scope, без цієї сесії.
    /// </summary>
    /// <remarks>⛔ Мутація: пакет через резолвер scope задачі — 22 із кешу сесії замість 100.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Відкрита_сесія_власників_задачі_не_віддає_прочитане_до_запису()
    {
        var world = await ArrangeAsync(3);
        await using var stand = NewStand(world);
        using var session = ((IOwnerReadSession)stand.JobCells).BeginOwnerReadSession();

        // Сесія задачі прочитала власників до запису — і тримає саме це значення.
        IReadOnlyList<long> ids = [.. world.Tables.Select(t => t.TableInstanceId)];
        var cached = await stand.JobCells.ReadSlicesAsync(ids, world.Doc.PeriodKey, CancellationToken.None);
        Assert.Equal(3, cached.Values.Count(s => s.Any(c => c.Value.ValueNumeric == 11m)));

        await using (var db = _builder.CreateContext())
        {
            foreach (var table in world.Tables)
            {
                Assert.Equal(1, await db.CellValues
                    .Where(c => c.PeriodKeyValue == (Year * 100) + 11 && c.ColumnDefId == table.MonthColumnDefIds[10])
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.ValueNumeric, 50m)));
            }
        }

        var stale = await stand.JobCells.ReadSlicesAsync(ids, world.Doc.PeriodKey, CancellationToken.None);
        Assert.Equal(3, stale.Values.Count(s => s.Any(c => c.Value.ValueNumeric == 11m)));   // інакше тест нічого не доводить

        Assert.Equal([100m, 100m, 100m], await stand.RunAsync(calculationRunId: 12));
    }

    // ── стенд ────────────────────────────────────────────────────────────

    private Stand NewStand(World world)
    {
        var counter = new OwnerQueryCounter();
        var options = new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .AddInterceptors(counter)
            .Options;
        var routing = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" })
            .Build();

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(world.Doc.DocumentId, world.Doc.PeriodKey.Value, Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(Year, ViewMonth, 1), new DateOnly(Year, ViewMonth, 31)));

        var written = new List<CalculationOutput>();
        var results = Substitute.For<ICalculationResultStore>();
        results
            .WriteResultsAsync(
                Arg.Any<long>(),
                Arg.Do<IReadOnlyList<CalculationOutput>>(o => { lock (written) { written.AddRange(o); } }),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase) { ["kg"] = new(world.UnitId, "kg", 1, 1m) },
            new Dictionary<string, int>(StringComparer.Ordinal)));

        var services = new ServiceCollection();
        services.AddScoped(_ => new EcrDbContext(options));
        services.AddScoped<IMethodologyStore>(sp => new MethodologyStore(sp.GetRequiredService<EcrDbContext>()));
        services.AddScoped<IConstantStore>(sp => new ConstantStore(sp.GetRequiredService<EcrDbContext>()));
        services.AddScoped<IMetadataCache>(sp => new MetadataCache(_memory, sp.GetRequiredService<EcrDbContext>()));
        services.AddScoped<IRowStore>(sp => new RowStore(
            sp.GetRequiredService<EcrDbContext>(), new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now)));
        services.AddScoped<ICellStore>(sp =>
        {
            var db = sp.GetRequiredService<EcrDbContext>();
            return new MonthRoutedCellStore(
                new NormalizedCellStore(db), new MonthColumnRouter(db, routing), sp.GetRequiredService<IMetadataCache>(), db);
        });
        services.AddSingleton(periods);
        services.AddSingleton(units);
        services.AddSingleton(results);
        services.AddSingleton(Substitute.For<ICalculationBindingStore>());
        services.AddSingleton(Substitute.For<IUnitOfWork>());
        services.AddSingleton<IFormulaEngine, RealFormulaEngine>();
        services.AddSingleton<CalendarContext>();
        services.AddScoped<ConstantResolver>();
        services.AddScoped<MethodologyResolver>();
        services.AddScoped<CalculationInputBuilder>();
        services.AddScoped<CalculationOutputWriter>();
        services.AddScoped<ICalculationModule, GenericCalculationModule>();

        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        var orchestrator = new CalculationOrchestrator(
            scope.ServiceProvider.GetRequiredService<MethodologyResolver>(),
            periods,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new CalculationLimits { MaxParallelism = 4 });

        return new Stand(world, provider, scope, orchestrator, counter, written);
    }

    private sealed class Stand(
        World world,
        ServiceProvider provider,
        IServiceScope scope,
        CalculationOrchestrator orchestrator,
        OwnerQueryCounter counter,
        List<CalculationOutput> written) : IAsyncDisposable
    {
        public int OwnerQueries => counter.Count;

        /// <summary>Сховище комірок scope ЗАДАЧІ — через нього оркестратор читає пакет (AC-7).</summary>
        public ICellStore JobCells => scope.ServiceProvider.GetRequiredService<ICellStore>();

        /// <summary>Один виклик оркестратора на період перегляду; значення <c>tons</c> рядка R1 кожної таблиці за Id екземпляра.</summary>
        public async Task<List<decimal>> RunAsync(long calculationRunId)
        {
            lock (written)
            {
                written.Clear();
            }

            await orchestrator.RunAsync(
                calculationRunId,
                world.Doc.DocumentId,
                world.Doc.PeriodKey,
                [.. world.Tables.Concat(world.Empty).Select((t, i) => new CalculationBindingRef(t.TableInstanceId, world.MethodologyIds[i]))],
                NoOpProgress.Instance,
                CancellationToken.None);

            lock (written)
            {
                return [.. written
                    .Where(o => o.Values.Count > 0)
                    .OrderBy(o => o.TableInstanceId)
                    .SelectMany(o => o.Values.Select(v => v.Value))];
            }
        }

        public async ValueTask DisposeAsync()
        {
            scope.Dispose();
            await provider.DisposeAsync();
        }
    }

    // ── світ ─────────────────────────────────────────────────────────────

    private sealed record World(
        TestDocument Doc, IReadOnlyList<TestDocument> Tables, IReadOnlyList<TestDocument> Empty, IReadOnlyList<int> MethodologyIds, int UnitId);

    /// <summary>
    /// Документ із <paramref name="tables"/> таблицями «місяці в колонках» (перегляд 202610, якір 202601, власник M11 —
    /// 202611, M11 рядка R1 = 11) і на кожну — опублікована методологія <c>tons = @M11 * 2</c>, правило «усі рядки».
    /// ✎ AC-5: плюс <paramref name="emptyTables"/> таких самих прив'язаних таблиць без жодної комірки.
    /// </summary>
    private async Task<World> ArrangeAsync(int tables, int emptyTables = 0)
    {
        var first = await _builder.BuildAsync(
            periodKey: (Year * 100) + ViewMonth, columnCount: 2, rowCount: 3,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);

        var all = new List<TestDocument> { first };
        for (var i = 1; i < tables; i++)
        {
            all.Add(await _builder.AddTableAsync(first, TableLayoutKind.MonthsInColumns, monthColumns: 12));
        }

        var empty = new List<TestDocument>();
        for (var i = 0; i < emptyTables; i++)
        {
            empty.Add(await _builder.AddTableAsync(first, TableLayoutKind.MonthsInColumns, monthColumns: 12));
        }

        for (var month = 1; month <= 12; month++)
        {
            await _builder.AddPeriodAsync(first, new PeriodKey((Year * 100) + month));
        }

        await using var db = _builder.CreateContext();
        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var methodologies = new List<int>();
        foreach (var table in all)
        {
            await _builder.AddPeriodInstanceAsync(table, new PeriodKey((Year * 100) + 1));
            var november = await _builder.AddPeriodInstanceAsync(table, new PeriodKey((Year * 100) + 11));
            db.CellValues.Add(new CellValue(
                new CellAddress(november.PeriodKey, november.RowIds[0], table.MonthColumnDefIds[10]),
                table.TableDefId, new CellValueData { ValueNumeric = 11m }));

            var m11 = await db.ColumnDefs.Where(c => c.Id == table.MonthColumnDefIds[10]).Select(c => c.Code).SingleAsync();
            methodologies.Add(await SeedMethodologyAsync(db, unit, $"@{m11} * 2"));
        }

        foreach (var table in empty)
        {
            await _builder.AddPeriodInstanceAsync(table, new PeriodKey((Year * 100) + 1));
            await _builder.AddPeriodInstanceAsync(table, new PeriodKey((Year * 100) + 11));
            var m11 = await db.ColumnDefs.Where(c => c.Id == table.MonthColumnDefIds[10]).Select(c => c.Code).SingleAsync();
            methodologies.Add(await SeedMethodologyAsync(db, unit, $"@{m11} * 2"));
        }

        await db.SaveChangesAsync();
        return new World(first, all, empty, methodologies, unit);
    }

    private static async Task<int> SeedMethodologyAsync(EcrDbContext db, int unit, string expression)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var methodology = new Methodology(
            EcrCode.Create($"PF_{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = $"PF {tag}" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        db.MethodologyFormulas.Add(version.AddFormula(EcrCode.Create("tons"), expression, FormulaResultType.Number, unit));
        db.MethodologyOutputs.Add(version.AddOutput(EcrCode.Create("tons"), unit, 1));
        db.MethodologyRules.Add(version.AddRule(EcrCode.Create("all"), "{}", 10));

        // Чотири очі (D-40): публікує інший користувач, ніж автор.
        version.Publish(publishedByUserId: 2, "PF", new DateOnly(2025, 1, 1), testsPassed: true, Now);
        await db.SaveChangesAsync();

        return methodology.Id;
    }

    /// <summary>
    /// SQL-команди комірок власників: проєкцію <c>OwnerPeriodKey</c> мають лише <c>OwnerCellsQuery</c> і
    /// <c>OwnerComputedCellsQuery</c> (другий — лише для версій YearWithMonthColumns; тут таких немає).
    /// </summary>
    private sealed class OwnerQueryCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[OwnerPeriodKey]", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _count);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class NoOpProgress : IJobProgress
    {
        public static readonly NoOpProgress Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
