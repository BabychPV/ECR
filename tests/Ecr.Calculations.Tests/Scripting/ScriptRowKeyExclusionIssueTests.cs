// tests/Ecr.Calculations.Tests/Scripting/ScriptRowKeyExclusionIssueTests.cs
using System.Text;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Functions;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ integ-water-v3 (AC-1): рядок, який скрипт виключив ЯВНО за ідентичністю (<c>where row.key != "S3_9"</c>, V3 води T7b_00), —
/// «виключено за задумом»: ні <c>NoMatchingRule</c>, ні підсумку <c>RowInactive</c>; решта рядків рахується як і раніше. Рядок,
/// якого скрипт не взяв з іншої причини, — і далі <c>NoMatchingRule</c>. Крізь справжній <see cref="CalculationOrchestrator"/>.
/// </summary>
/// <remarks>
/// Мутація (локально, не комітити): у <c>CalculationOrchestrator.UnmatchedRowsOf</c> не додавати <c>ExcludedByKeyKeys</c> до
/// закритих — <c>Службовий_рядок_виключений_за_ключем_не_дає_проблем</c> червоніє (S3_9 повертається як NoMatchingRule).
/// ✎ R3: виключення за ключем — лише коли ВСІ речення, де рядок активний, відкидають його за ключем (тести з кількома реченнями).
/// </remarks>
public sealed class ScriptRowKeyExclusionIssueTests
{
    private const long DocumentId = 209_901_700;
    private const int RunPeriod = 209901;
    private const int TemplateVersionId = 1;
    private const long Instance = 500;
    private const int TableDef = 10;
    private const int StatusColumn = 101;
    private const int VolumeColumn = 102;
    private const int MethodologyId = 71;
    private const int VersionId = 7101;

    private const string WaterV3 = """
        rows from T7b_00
            where row.key != "S3_9"
            active when row.key == "S3_9" || row.Land_Status == "RUNNING";
        output S : kg = row.V;
        """;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "integ-water-v3-AC-1")]
    public async Task Службовий_рядок_виключений_за_ключем_не_дає_проблем_а_решта_рахується()
    {
        var stand = new Stand(WaterV3);

        var (profile, written) = await stand.RunAsync();

        // S3_9 — ні NoMatchingRule, ні в підсумку неактивних; T3 (NOTRUNNING) — підсумок RowInactive, як і до виправлення.
        Assert.Empty(profile.UnmatchedRows);
        Assert.Equal([new InactiveRowsSummary(Instance, 4, "T3", 1, DocumentId, MethodologyId)], profile.InactiveTables);
        Assert.DoesNotContain(profile.RowStatuses, r => r.RowKey == "S3_9");

        // Значення решти рядків — без змін: T1 = 2, T2 = 5; S3_9 і T3 не рахуються.
        var byRow = written.ToDictionary(o => o.SourceRowKey!, o => o.Values.Single().Value);
        Assert.Equal(new Dictionary<string, decimal> { ["T1"] = 2m, ["T2"] = 5m }, byRow);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "integ-water-v3-AC-1")]
    public async Task Рядок_не_взятий_з_іншої_причини_і_далі_дає_NoMatchingRule()
    {
        // Без умови на ключ: S3_9 (статусу немає) і T3 (NOTRUNNING) where не бере — обидва «немає правила».
        var stand = new Stand("""
            rows from T7b_00 where row.Land_Status == "RUNNING";
            output S : kg = row.V;
            """);

        var (profile, written) = await stand.RunAsync();

        Assert.Equal(
            [new UnmatchedRow(Instance, 1, "S3_9", DocumentId, MethodologyId), new UnmatchedRow(Instance, 4, "T3", DocumentId, MethodologyId)],
            profile.UnmatchedRows);
        Assert.Equal(2, written.Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "integ-water-v3-AC-1")]
    public async Task Умова_що_змішує_ключ_з_колонкою_не_є_виключенням_за_ключем()
    {
        // `row.key != "S3_9" || …` — не кон'юнкт лише на ключ: S3_9 лишається «немає правила» (консервативно).
        var stand = new Stand("""
            rows from T7b_00
                where row.key != "S3_9" || row.Land_Status == "RUNNING"
                active when row.key == "S3_9" || row.Land_Status == "RUNNING";
            output S : kg = row.V;
            """);

        var (profile, _) = await stand.RunAsync();

        Assert.Equal([new UnmatchedRow(Instance, 1, "S3_9", DocumentId, MethodologyId)], profile.UnmatchedRows);
    }

    /// <summary>
    /// ✎ R3 (HIGH): білий список за ключем + речення за колонкою — рядок, якого не взяло жодне, НЕ «виключено за ключем».
    /// Мутація: повернути ранній <c>return true</c> у <c>ExcludedByKey</c> (досить одного речення) — тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "integ-water-v3-AC-1")]
    public async Task Білий_список_за_ключем_і_речення_за_колонкою_лишають_NoMatchingRule()
    {
        var stand = new Stand("""
            rows from T7b_00 where row.key == "S3_9";
            rows from LAND.T7b_00 where row.Land_Status == "RUNNING";
            output S : kg = row.V;
            """, templateCode: "LAND");

        var (profile, _) = await stand.RunAsync();

        // T3 (NOTRUNNING) не взяло жодне речення: перше відкинуло його за ключем, друге — за колонкою.
        Assert.Equal([new UnmatchedRow(Instance, 4, "T3", DocumentId, MethodologyId)], profile.UnmatchedRows);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "integ-water-v3-AC-1")]
    public async Task Білий_список_in_і_речення_за_колонкою_лишають_NoMatchingRule()
    {
        var stand = new Stand("""
            rows from T7b_00 where row.key in ("S3_9", "T1");
            rows from LAND.T7b_00 where row.Land_Status == "NOTRUNNING";
            output S : kg = row.V;
            """, templateCode: "LAND");

        var (profile, _) = await stand.RunAsync();

        Assert.Equal([new UnmatchedRow(Instance, 3, "T2", DocumentId, MethodologyId)], profile.UnmatchedRows);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "integ-water-v3-AC-1")]
    public async Task Два_речення_обидва_виключають_за_ключем_проблеми_немає()
    {
        var stand = new Stand("""
            rows from T7b_00 where row.key != "S3_9" && row.Land_Status == "RUNNING";
            rows from LAND.T7b_00 where row.key != "S3_9" && row.Land_Status == "NOTRUNNING";
            output S : kg = row.V;
            """, templateCode: "LAND");

        var (profile, written) = await stand.RunAsync();

        Assert.Empty(profile.UnmatchedRows);
        Assert.Empty(profile.InactiveTables);
        Assert.Equal(
            new Dictionary<string, decimal> { ["T1"] = 2m, ["T2"] = 5m, ["T3"] = 7m },
            written.ToDictionary(o => o.SourceRowKey!, o => o.Values.Single().Value));
    }

    /// <summary>Стенд: справжні оркестратор, резолвер, селектор, збирач входів і модуль скрипта; сховища — підміни.</summary>
    private sealed class Stand
    {
        private readonly ServiceProvider _provider;
        private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
        private readonly ICalculationResultStore _results = Substitute.For<ICalculationResultStore>();

        /// <param name="script">Текст скрипта.</param>
        /// <param name="templateCode">
        /// Код шаблону версії шаблону стенда: два речення на одну таблицю можливі лише як <c>T</c> і <c>Шаблон.T</c>
        /// (<c>duplicateTable</c> забороняє однакові); <c>null</c> — селектор без кодів шаблонів.
        /// </param>
        public Stand(string script, string? templateCode = null)
        {
            var store = Substitute.For<IMethodologyStore>();
            var version = PublishedScriptVersion(script);
            store.GetPublishedVersionsAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns([version]);
            store.GetScriptAsync(VersionId, Arg.Any<CancellationToken>())
                .Returns(new MethodologyScript(script, null, MethodologyEngine.Script, false, version.NumericMode));
            store.ResolveImportsAsync(VersionId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns([]);
            store.GetOutputsAsync(VersionId, Arg.Any<CancellationToken>())
                .Returns([new MethodologyOutput(VersionId, EcrCode.Create("S"), 1, 1)]);
            store.GetSubstancesAsync(VersionId, Arg.Any<CancellationToken>()).Returns([]);
            store.GetRulesAsync(VersionId, Arg.Any<CancellationToken>()).Returns([]);
            store.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<ColumnResultBinding>)[]);

            _periods.FindPeriodBoundsAsync(DocumentId, RunPeriod, Arg.Any<CancellationToken>())
                .Returns(new PeriodBounds(new DateOnly(2099, 1, 1), new DateOnly(2099, 1, 31)));

            var table = new TableInstanceRef(Instance, DocumentId, TableDef, TemplateVersionId, RunPeriod);
            var rows = Substitute.For<IRowStore>();
            rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns([table]);
            rows.ResolveTableInstanceAsync(Instance, Arg.Any<CancellationToken>()).Returns(table);
            rows.GetRowIdsAsync(Instance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["S3_9"] = 5001, ["T1"] = 5002, ["T2"] = 5003, ["T3"] = 5004,
                });

            // S3_9 — службовий рядок об'єму без статусу; T1/T2 — RUNNING; T3 — NOTRUNNING.
            var cells = Substitute.For<ICellStore>();
            cells.ReadSliceAsync(Instance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(
                [
                    Cell(5001, VolumeColumn, new CellValueData { ValueNumeric = 100m }),
                    Cell(5002, StatusColumn, new CellValueData { ValueString = "RUNNING" }),
                    Cell(5002, VolumeColumn, new CellValueData { ValueNumeric = 2m }),
                    Cell(5003, StatusColumn, new CellValueData { ValueString = "RUNNING" }),
                    Cell(5003, VolumeColumn, new CellValueData { ValueNumeric = 5m }),
                    Cell(5004, StatusColumn, new CellValueData { ValueString = "NOTRUNNING" }),
                    Cell(5004, VolumeColumn, new CellValueData { ValueNumeric = 7m }),
                ]);

            var metadata = Substitute.For<IMetadataCache>();
            metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(Snapshot());

            var units = Substitute.For<IUnitCatalog>();
            units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
                new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase) { ["kg"] = new(1, "kg", 1, 1m) },
                new Dictionary<string, int>(StringComparer.Ordinal)));

            var bindingStore = Substitute.For<ICalculationBindingStore>();
            bindingStore.ListOutputScalesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlyDictionary<string, byte?>)new Dictionary<string, byte?>(StringComparer.OrdinalIgnoreCase));

            var services = new ServiceCollection();
            services.AddSingleton(store);
            services.AddSingleton(_periods);
            services.AddSingleton(rows);
            services.AddSingleton(cells);
            services.AddSingleton(metadata);
            services.AddSingleton(units);
            services.AddSingleton(bindingStore);
            services.AddSingleton(_results);
            services.AddSingleton(Substitute.For<IRegistryStore>());
            services.AddSingleton(Substitute.For<IUnitOfWork>());
            services.AddSingleton(new Evaluator(new FunctionRegistry()));
            services.AddSingleton<ScriptProgramCache>();
            services.AddSingleton<CalendarContext>();
            services.AddScoped<ScriptRunContext>();
            services.AddScoped<MethodologyResolver>();
            services.AddScoped<CalculationInputBuilder>();
            services.AddScoped<CalculationOutputWriter>();
            if (templateCode is null)
            {
                services.AddScoped<ScriptRowSelector>();
            }
            else
            {
                // Лише селектору: модуль скрипта лишається без сховища рантайму, як і в інших стендах.
                var templates = Substitute.For<IScriptRuntimeStore>();
                templates.GetTemplateCodesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                    .Returns((IReadOnlyDictionary<int, string>)new Dictionary<int, string> { [TemplateVersionId] = templateCode });
                services.AddScoped(p => new ScriptRowSelector(
                    p.GetRequiredService<MethodologyResolver>(), p.GetRequiredService<IMetadataCache>(), templates));
            }

            services.AddScoped<ScriptCalculationModule>();
            services.AddScoped<ICalculationModule>(p => p.GetRequiredService<ScriptCalculationModule>());
            _provider = services.BuildServiceProvider();
        }

        public async Task<(ModuleProfile Profile, List<CalculationOutput> Written)> RunAsync()
        {
            var orchestrator = new CalculationOrchestrator(
                _provider.GetRequiredService<MethodologyResolver>(),
                _periods,
                _provider.GetRequiredService<IServiceScopeFactory>());

            var profile = await orchestrator.RunAsync(
                1,
                DocumentId,
                new PeriodKey(RunPeriod),
                [new CalculationBindingRef(Instance, MethodologyId)],
                NoOpProgress.Instance,
                CancellationToken.None);

            List<CalculationOutput> written = [.. _results.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(ICalculationResultStore.WriteResultsAsync))
                .SelectMany(c => c.GetArguments())
                .OfType<IEnumerable<CalculationOutput>>()
                .SelectMany(o => o)];
            return (profile, written);
        }

        private static MethodologyVersion PublishedScriptVersion(string script)
        {
            var utcNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var version = new MethodologyVersion(
                MethodologyId, "1.0.0.0", CalculationLevel.Configuration, createdByUserId: 1, utcNow);
            version.SetScript(script, Encoding.UTF8.GetBytes(script));
            version.SwitchEngine(MethodologyEngine.Script);
            version.Publish(
                publishedByUserId: 2,
                changeReason: "стенд тесту",
                effectiveFrom: new DateOnly(2025, 1, 1),
                testsPassed: true,
                utcNow);

            typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(version, VersionId);
            return version;
        }

        private static TemplateVersionSnapshot Snapshot()
        {
            var sheet = new SheetDef(TemplateVersionId, EcrCode.Create("S1"), Text("Sheet"), 1);
            SetId(sheet, 1);
            var columns = new Dictionary<int, ColumnDef>();
            var def = new TableDef(
                sheet.Id, EcrCode.Create("T7b_00"), Text("T7b_00"), TableDef, TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
            SetId(def, TableDef);
            (int Id, string Code, CellDataType Type)[] specs =
                [(StatusColumn, "Land_Status", CellDataType.String), (VolumeColumn, "V", CellDataType.Decimal)];
            for (var i = 0; i < specs.Length; i++)
            {
                var column = new ColumnDef(TableDef, EcrCode.Create(specs[i].Code), Text(specs[i].Code), i + 1, specs[i].Type);
                SetId(column, specs[i].Id);
                def.AddColumn(column);
                columns[column.Id] = column;
            }

            sheet.AddTable(def);
            return new TemplateVersionSnapshot(
                TemplateVersionId, 1, [sheet], columns, new Dictionary<(int, string), RowDef>());
        }

        private static CellRecord Cell(long rowId, int columnId, CellValueData value)
            => new(new CellAddress(new PeriodKey(RunPeriod), rowId, columnId), TableDef, value);

        private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

        private static void SetId<T>(T entity, int id)
            where T : Entity<int>
            => typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(entity, id);
    }

    private sealed class NoOpProgress : IJobProgress
    {
        public static readonly NoOpProgress Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
