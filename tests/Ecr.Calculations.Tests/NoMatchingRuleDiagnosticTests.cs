// tests/Ecr.Calculations.Tests/NoMatchingRuleDiagnosticTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// L-4 (Land Demo): рядок, якому не підійшло жодне правило, не рахується МОВЧКИ.
/// Тепер прогін повертає діагностику «No matching rule … row N» (номер рядка й публічний
/// ключ; значень комірок немає), а решта рядків рахується як і раніше.
/// </summary>
/// <remarks>
/// ⚠ «Не підійшло» — це жодне правило жодної прив'язки цієї таблиці у прогоні: дві методології
/// на одну таблицю з доповняльними правилами (одна бере CO2, інша NOx) не дають діагностики
/// на рядки, які закрила хоч одна з них.
/// Мутація: прибрати підрахунок <c>UnmatchedRows</c> в <c>CalculationOrchestrator.RunAsync</c> —
/// червоні перший і третій тести.
/// </remarks>
public sealed class NoMatchingRuleDiagnosticTests
{
    private const long DocumentId = 700;
    private const long TableInstance = 500;
    private const int TemplateVersion = 3;
    private const int Period = 202601;
    private const int FuelColumn = 11;
    private const int StatusColumn = 12;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task Рядок_без_правила_дає_діагностику_з_номером_а_решта_рахується()
    {
        var provider = Arrange([(Methodology: 42, Version: 71, Rule: $$"""{"{{FuelColumn}}":"Gas"}""")]);

        var profile = await Run(provider, [42]);

        // Рядок 1 (Gas) закрило правило; рядки 2 (Diesel) і 3 (Coal) — ні.
        Assert.Equal(
            [new UnmatchedRow(TableInstance, 2, "R001", DocumentId, 42), new UnmatchedRow(TableInstance, 3, "R002", DocumentId, 42)],
            profile.UnmatchedRows);
        Assert.Equal(1, profile.Stats.Single().Rows);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task Усі_рядки_закрито_правилом_діагностики_немає()
    {
        var provider = Arrange([(Methodology: 42, Version: 71, Rule: "{}")]);

        var profile = await Run(provider, [42]);

        Assert.Empty(profile.UnmatchedRows);
        Assert.Equal(3, profile.Stats.Single().Rows);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task Доповняльні_правила_двох_методологій_лишають_діагностику_лише_на_нікому_не_закриті()
    {
        var provider = Arrange(
        [
            (Methodology: 42, Version: 71, Rule: $$"""{"{{FuelColumn}}":"Gas"}"""),
            (Methodology: 43, Version: 72, Rule: $$"""{"{{FuelColumn}}":"Diesel"}"""),
        ]);

        var profile = await Run(provider, [42, 43]);

        // Coal (рядок 3) не закрила жодна з двох; методологія рядка - з найменшим Id (42).
        Assert.Equal([new UnmatchedRow(TableInstance, 3, "R002", DocumentId, 42)], profile.UnmatchedRows);
    }

    /// <summary>
    /// D14: рядок зі статусом Removed при правилі «Running» — не рахується, і діагностика ПОТРАПЛЯЄ У ПРОФІЛЬ
    /// прогону (<c>ModulesProfileJson</c>), а не лише в повідомлення задачі: читач ключа бачить саме цей рядок.
    /// </summary>
    /// <remarks>
    /// Мутація: прибрати <c>unmatched</c> з <c>ModuleProfile.ToJson</c> (або <c>DocumentId</c> з рядка) —
    /// червоніє перша перевірка читання профілю.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task Рядок_Removed_при_правилі_Running_лишає_ключ_у_збереженому_профілі()
    {
        var provider = Arrange(
            [(Methodology: 42, Version: 71, Rule: $$"""{"{{FuelColumn}}":"Gas","{{StatusColumn}}":"Running"}""")],
            [
                Cell(1000, FuelColumn, "Gas"), Cell(1000, StatusColumn, "Running"),
                Cell(1001, FuelColumn, "Gas"), Cell(1001, StatusColumn, "Removed"),
                Cell(1002, FuelColumn, "Gas"), Cell(1002, StatusColumn, "Running"),
            ]);

        var profile = await Run(provider, [42]);

        Assert.Equal(2, profile.Stats.Single().Rows);
        var stored = ModuleProfile.ReadUnmatched(profile.ToJson(), DocumentId);
        Assert.NotNull(stored);
        Assert.Equal(1, stored.Count);
        Assert.Equal([new UnmatchedRow(TableInstance, 2, "R001", DocumentId)], stored.Rows);
        Assert.Null(ModuleProfile.ReadUnmatched(profile.ToJson(), DocumentId + 1));
    }

    /// <summary>
    /// D14: версія без правил рядків не читає (<c>AllRowKeys = null</c>) — діагностики немає, у профілі ключа
    /// <c>unmatched</c> теж. Про відсутність правил кажуть <c>methodologies.noRules</c> і попередження публікації.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-13.9")]
    public async Task Версія_без_правил_не_дає_діагностики_і_ключа_unmatched()
    {
        var provider = Arrange([(Methodology: 42, Version: 71, Rule: null)]);

        var profile = await Run(provider, [42]);

        Assert.Empty(profile.UnmatchedRows);
        Assert.DoesNotContain("unmatched", profile.ToJson(), StringComparison.Ordinal);
        Assert.Null(ModuleProfile.ReadUnmatched(profile.ToJson(), DocumentId));
    }

    /// <summary>
    /// D-425: рядок, відсіяний фільтром активності, — «виключений», а не «непокритий»: діагностики «не підійшло
    /// правило» на нього немає. Мутація: не додавати <c>Excluded</c> у <c>UnmatchedRowsOf</c> — діагностика на
    /// рядок Removed повертається, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-425")]
    public async Task Рядок_відсіяний_фільтром_активності_не_потрапляє_в_непокриті()
    {
        var activity = Substitute.For<IRowActivityFilterSource>();
        activity.ResolveForVersionAsync(71, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new RowActivityFilterResolution(
                "77", new Dictionary<int, IReadOnlyList<int>> { [3] = [StatusColumn] }));

        var provider = Arrange(
            [(Methodology: 42, Version: 71, Rule: $$"""{"{{FuelColumn}}":"Gas"}""")],
            [
                Cell(1000, FuelColumn, "Gas"), StatusEntry(1000, 77),
                Cell(1001, FuelColumn, "Diesel"), StatusEntry(1001, 78),
                Cell(1002, FuelColumn, "Coal"), StatusEntry(1002, 77),
            ],
            activity);

        var profile = await Run(provider, [42]);

        // Diesel/Removed виключено фільтром; Coal/Running — справді без правила.
        Assert.Equal([new UnmatchedRow(TableInstance, 3, "R002", DocumentId, 42)], profile.UnmatchedRows);
        Assert.Equal(1, profile.Stats.Single().Rows);
    }

    /// <summary>
    /// B66 (рішення координатора 13.11): рядки, відсіяні фільтром активності, не мовчать — ОДИН підсумок на таблицю з
    /// першим рядком і кількістю (не проблема на рядок: у Land неактивні рядки — виключення за задумом).
    /// </summary>
    /// <remarks>
    /// Мутація: не записувати <c>InactiveRowsOf</c> у профіль у <c>CalculationOrchestrator.RunAsync</c> (або рахувати
    /// кількість без <c>excluded.Contains</c>) — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-425")]
    public async Task Відсіяні_фільтром_активності_рядки_дають_один_підсумок_на_таблицю_з_кількістю()
    {
        var activity = Substitute.For<IRowActivityFilterSource>();
        activity.ResolveForVersionAsync(71, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new RowActivityFilterResolution(
                "77", new Dictionary<int, IReadOnlyList<int>> { [3] = [StatusColumn] }));

        var provider = Arrange(
            [(Methodology: 42, Version: 71, Rule: "{}")],
            [
                Cell(1000, FuelColumn, "Gas"), StatusEntry(1000, 77),
                Cell(1001, FuelColumn, "Diesel"), StatusEntry(1001, 78),
                Cell(1002, FuelColumn, "Coal"), StatusEntry(1002, 78),
            ],
            activity);

        var profile = await Run(provider, [42]);

        Assert.Equal([new InactiveRowsSummary(TableInstance, 2, "R001", 2, DocumentId, 42)], profile.InactiveTables);
        Assert.Empty(profile.UnmatchedRows);
        Assert.Equal(1, profile.Stats.Single().Rows);
    }

    /// <summary>
    /// B66 (F13 S1): методологія A з фільтром активності рядок відсіює, а B без фільтра на тій самій таблиці його закриває —
    /// рядок пораховано, підсумку RowInactive немає. Мутація: прибрати <c>!matched.Contains(...)</c> у
    /// <c>InactiveRowsOf</c> — тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-425")]
    public async Task Рядок_відсіяний_однією_прив_язкою_але_закритий_іншою_підсумку_не_дає()
    {
        var activity = Substitute.For<IRowActivityFilterSource>();
        activity.ResolveForVersionAsync(71, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new RowActivityFilterResolution(
                "77", new Dictionary<int, IReadOnlyList<int>> { [3] = [StatusColumn] }));

        var provider = Arrange(
            [
                (Methodology: 42, Version: 71, Rule: "{}"),
                (Methodology: 43, Version: 72, Rule: $$"""{"{{FuelColumn}}":"Diesel"}"""),
            ],
            [
                Cell(1000, FuelColumn, "Gas"), StatusEntry(1000, 77),
                Cell(1001, FuelColumn, "Diesel"), StatusEntry(1001, 78),
                Cell(1002, FuelColumn, "Coal"), StatusEntry(1002, 78),
            ],
            activity);

        var profile = await Run(provider, [42, 43]);

        // Diesel (R001) відсіяла A, але закрила B; Coal (R002) не закрив ніхто — у підсумку лише він.
        Assert.Equal([new InactiveRowsSummary(TableInstance, 3, "R002", 1, DocumentId, 42)], profile.InactiveTables);
    }

    /// <summary>B66: без фільтра активності підсумку RowInactive немає.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_фільтра_активності_підсумку_немає()
    {
        var provider = Arrange([(Methodology: 42, Version: 71, Rule: $$"""{"{{FuelColumn}}":"Gas"}""")]);

        var profile = await Run(provider, [42]);

        Assert.Empty(profile.InactiveTables);
    }

    /// <summary>
    /// ✎ R3 F2 (AC-8/AC-9, human 29.11 Q1): the run records what EACH methodology did with each row — counted, excluded
    /// because the status is inactive, excluded because it is empty; a row a methodology does not select gets no entry.
    /// Folded per row: Calculated / Partly / Not calculated — inactive / — empty status.
    /// </summary>
    /// <remarks>
    /// Mutation (build OK): drop <c>profile.RecordRowStatuses</c> in <c>CalculationOrchestrator.RunAsync</c> — red; record every
    /// excluded key as inactive (ignore <c>ExcludedEmptyKeys</c>) — red (R002 must be «empty status»).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "R3-F2-AC8")]
    public async Task Прогін_записує_по_рядку_і_методології_враховано_чи_ні_і_чому()
    {
        var activity = Substitute.For<IRowActivityFilterSource>();
        activity.ResolveForVersionAsync(71, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new RowActivityFilterResolution(
                "77", new Dictionary<int, IReadOnlyList<int>> { [3] = [StatusColumn] }));

        // 42 — all rows, Running only; 43 — Diesel rows, no activity filter.
        var provider = Arrange(
            [
                (Methodology: 42, Version: 71, Rule: "{}"),
                (Methodology: 43, Version: 72, Rule: $$"""{"{{FuelColumn}}":"Diesel"}"""),
            ],
            [
                Cell(1000, FuelColumn, "Gas"), StatusEntry(1000, 77),
                Cell(1001, FuelColumn, "Diesel"), StatusEntry(1001, 78),
                Cell(1002, FuelColumn, "Coal"),
            ],
            activity);

        var profile = await Run(provider, [42, 43]);

        var stored = profile.RowStatuses
            .Select(r => (r.TableInstanceId, r.RowKey, r.MethodologyId, r.Reason))
            .Order()
            .ToList();
        Assert.Equal(
            [
                (TableInstance, "R000", 42, RowCalculationReason.Counted),
                (TableInstance, "R001", 42, RowCalculationReason.ExcludedInactive),
                (TableInstance, "R001", 43, RowCalculationReason.Counted),
                (TableInstance, "R002", 42, RowCalculationReason.ExcludedEmptyStatus),
            ],
            stored);
        Assert.All(profile.RowStatuses, r => Assert.Equal(DocumentId, r.DocumentId));

        RowCalculationStatus? Of(string key)
            => RowCalculationStatusRule.Of(profile.RowStatuses.Where(r => r.RowKey == key).Select(r => r.Reason));
        Assert.Equal(RowCalculationStatus.Calculated, Of("R000"));
        Assert.Equal(RowCalculationStatus.Partly, Of("R001"));
        Assert.Equal(RowCalculationStatus.NotCalculatedEmptyStatus, Of("R002"));

        // Not in the stored JSON profile (the table is the store).
        Assert.DoesNotContain("R000", profile.ToJson(), StringComparison.Ordinal);
    }

    private static CellRecord StatusEntry(long rowId, long entryId)
        => new(
            new CellAddress(new PeriodKey(Period), rowId, StatusColumn),
            TableDefId: 3,
            new CellValueData { ValueRegistryEntryId = entryId });

    private static async Task<ModuleProfile> Run(ServiceProvider provider, int[] methodologies)
    {
        var orchestrator = new CalculationOrchestrator(
            provider.GetRequiredService<MethodologyResolver>(),
            provider.GetRequiredService<IPeriodStore>(),
            provider.GetRequiredService<IServiceScopeFactory>());

        return await orchestrator.RunAsync(
            calculationRunId: 1,
            DocumentId,
            new PeriodKey(Period),
            [.. methodologies.Select(m => new CalculationBindingRef(TableInstance, m))],
            NoOpProgress.Instance,
            CancellationToken.None);
    }

    /// <summary>Три рядки: Gas, Diesel, Coal у колонці палива. Кожна методологія — своє правило.</summary>
    private static ServiceProvider Arrange(
        IReadOnlyList<(int Methodology, int Version, string? Rule)> methodologies,
        IReadOnlyList<CellRecord>? slice = null,
        IRowActivityFilterSource? activity = null)
    {
        var store = Substitute.For<IMethodologyStore>();
        var periods = Substitute.For<IPeriodStore>();

        foreach (var (methodology, version, rule) in methodologies)
        {
            var formula = new MethodologyFormula(version, EcrCode.Create("Total"), "1 + 1");
            formula.SetEvaluationOrder(1);

            store.GetPublishedVersionsAsync(methodology, Arg.Any<CancellationToken>())
                 .Returns([PublishedVersion(methodology, version)]);
            store.GetRulesAsync(version, Arg.Any<CancellationToken>())
                 .Returns(rule is null
                     ? []
                     : [new MethodologyRule(version, EcrCode.Create("RULE"), rule, priority: 10)]);
            store.GetFormulasAsync(version, Arg.Any<CancellationToken>()).Returns([formula]);
            store.GetSubstancesAsync(version, Arg.Any<CancellationToken>()).Returns([]);
            store.GetOutputsAsync(version, Arg.Any<CancellationToken>())
                 .Returns([new MethodologyOutput(version, EcrCode.Create("Total"), unitId: 1)]);
        }

        periods.FindPeriodBoundsAsync(DocumentId, Period, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(TableInstance, DocumentId, 3, TemplateVersion, Period));
        rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, long> { ["R000"] = 1000, ["R001"] = 1001, ["R002"] = 1002 });

        var cells = Substitute.For<ICellStore>();
        cells.ReadSliceAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(
            slice ??
            [
                Cell(1000, "Gas"),
                Cell(1001, "Diesel"),
                Cell(1002, "Coal"),
            ]);

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(
                TemplateVersion, 0, [],
                new Dictionary<int, ColumnDef>(),
                new Dictionary<(int TableDefId, string RowKey), RowDef>()));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase) { ["kg"] = new(1, "kg", 1, 1m) },
            new Dictionary<string, int>(StringComparer.Ordinal)));

        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddSingleton(periods);
        services.AddSingleton(rows);
        services.AddSingleton(cells);
        services.AddSingleton(metadata);
        services.AddSingleton(units);
        if (activity is not null)
        {
            services.AddSingleton<Ecr.Application.Ports.IRowExclusion>(new Ecr.Application.Calculations.RowExclusion.RowExclusionProvider(store, activity));
        }

        services.AddSingleton(Substitute.For<IConstantStore>());
        services.AddSingleton(Substitute.For<ICalculationBindingStore>());
        services.AddSingleton(Substitute.For<ICalculationResultStore>());
        services.AddSingleton(Substitute.For<IUnitOfWork>());
        services.AddSingleton<IFormulaEngine, RealFormulaEngine>();
        services.AddSingleton<CalendarContext>();
        services.AddScoped<ConstantResolver>();
        services.AddScoped<MethodologyResolver>();
        services.AddScoped<CalculationInputBuilder>();
        services.AddScoped<CalculationOutputWriter>();
        services.AddScoped<ICalculationModule, GenericCalculationModule>();

        return services.BuildServiceProvider();
    }

    private static CellRecord Cell(long rowId, string value) => Cell(rowId, FuelColumn, value);

    private static CellRecord Cell(long rowId, int column, string value)
        => new(
            new CellAddress(new PeriodKey(Period), rowId, column),
            TableDefId: 3,
            new CellValueData { ValueString = value });

    private static MethodologyVersion PublishedVersion(int methodologyId, int versionId)
    {
        var utcNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var version = new MethodologyVersion(
            methodologyId, "1.0.0.0", CalculationLevel.Configuration, createdByUserId: 1, utcNow);

        version.Publish(
            publishedByUserId: 2,
            changeReason: "стенд тесту",
            effectiveFrom: new DateOnly(2025, 1, 1),
            testsPassed: true,
            utcNow);

        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(version, versionId);

        return version;
    }

    private sealed class NoOpProgress : IJobProgress
    {
        public static readonly NoOpProgress Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
