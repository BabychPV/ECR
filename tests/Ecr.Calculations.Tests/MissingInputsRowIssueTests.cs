// tests/Ecr.Calculations.Tests/MissingInputsRowIssueTests.cs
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
/// AN-164 (live doc 96, LTD-A41 C12_02, 11.11): рядок закрито правилом, але формулам бракує аргументів
/// (<c>Land_Measure_MaximumConsumption?</c>, <c>Density0</c>, … без комірок) — 0 результатів, 0 невдалих кроків (вихід
/// <c>#NULL</c> рахується як «немає значення») і жодної проблеми: тихий нуль. Тепер такий рядок лишає слід —
/// <see cref="ModuleProfile.MissingInputRows"/> (з нього завершення пише проблему <c>MissingInputs</c>).
/// </summary>
/// <remarks>
/// Мутація: прибрати додавання в <c>missingInputs</c> у <c>CalculationOrchestrator.ExecuteAsync</c> (або
/// <c>MissingArguments</c> у <c>GenericCalculationModule.ExecuteAsync</c>) — червоніють перші два тести.
/// </remarks>
public sealed class MissingInputsRowIssueTests
{
    private const long DocumentId = 700;
    private const long TableInstance = 500;
    private const int TemplateVersion = 3;
    private const int Period = 202601;
    private const int FuelColumn = 11;
    private const int QtyColumn = 12;
    private const int Methodology = 42;
    private const int Version = 71;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядок_без_необовязкового_аргументу_не_дає_значень_і_лишає_слід()
    {
        var profile = await RunAsync("@Qty? * 2", [5m, null, 7m]);

        // Рядки 1 і 3 дали значення; рядок 2 — ні, бо Qty немає: слід з номером, ключем і методологією.
        Assert.Equal([new RejectedRow(TableInstance, 2, "R001", DocumentId, Methodology)], profile.MissingInputRows);
        Assert.Empty(profile.RejectedRows);
        Assert.Empty(profile.UnmatchedRows);
    }

    /// <summary>
    /// AN-164b: прогін записує, ЯКИХ аргументів бракувало рядку, і вони доживають до <c>ModulesProfileJson</c> — звідти їх
    /// називає читання проблем (а не здогад за формулами). Мутація: не передати <c>MissingArguments</c> у профіль —
    /// червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Аргументи_яких_бракувало_доживають_до_профілю_прогону()
    {
        var profile = await RunAsync("@Qty? * 2 + @Density? * 0", [null]);

        var row = Assert.Single(profile.MissingInputRows);
        Assert.Equal(["Qty", "Density"], profile.MissingArgumentsOf(row));
        Assert.Equal(
            ["Qty", "Density"],
            ModuleProfile.ReadMissingArguments(profile.ToJson(), DocumentId)[(TableInstance, "R000", Methodology)]);
        Assert.Empty(ModuleProfile.ReadMissingArguments(profile.ToJson(), DocumentId + 1));
    }

    /// <summary>
    /// ✎ D-578 (Q2, рішення людини 26.11: «бракує даних — не 0»): рядок, що дав ЧАСТИНУ виходів (Count), а вихід, якому
    /// бракує поля (Total ← Qty), не дав, — теж названа проблема MissingInputs з аргументом, а не тихий пропуск.
    /// Рядок з усіма виходами — без сліду.
    /// </summary>
    /// <remarks>
    /// Мутація (локально): у <c>GenericCalculationModule</c> повернути умову <c>values.Count == 0</c> (або в
    /// <c>CalculationOrchestrator</c> — <c>output.Values.Count == 0 &amp;&amp;</c>) — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-578")]
    public async Task D578_рядок_з_частиною_виходів_і_порожнім_полем_дає_названу_проблему()
    {
        var profile = await RunAsync("@Qty * 2", [5m, null], second: "1");

        var row = Assert.Single(profile.MissingInputRows);
        Assert.Equal(new RejectedRow(TableInstance, 2, "R001", DocumentId, Methodology), row);
        Assert.Equal(["Qty"], profile.MissingArgumentsOf(row));
    }

    /// <summary>
    /// ✎ Огляд M3 (D-578): рядок з частиною виходів називає лише аргументи ВІДСУТНІХ виходів — поле, яке читає лише вихід, що
    /// вже є (тут Density у гілці Total, яку не взято), рядок не винить.
    /// </summary>
    /// <remarks>Мутація (локально): у <c>MissingArgumentsOf</c> ігнорувати <c>reachable</c> (усі формули) — червоний (Density).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-578")]
    public async Task M3_частковий_рядок_називає_лише_аргументи_відсутніх_виходів()
    {
        var profile = await RunAsync("if(@Qty > 0, 1, @Density)", [5m], second: "@Extra * 1");

        var row = Assert.Single(profile.MissingInputRows);
        Assert.Equal(["Extra"], profile.MissingArgumentsOf(row));
    }

    /// <summary>
    /// ✎ b26 land-stationary-arg (замінює «M3: обидві проблеми»): рядок з частиною виходів, де відсутній вихід упав ЛИШЕ з
    /// <c>#ARG</c> (поле порожнє), має одну проблему — MissingInputs з назвою поля; StepError повторював би ту саму причину
    /// (live doc 96, 3.00 Stationary Equipment: «крок упав» + «бракує входів» на порожні Running hours). Значення рядка без
    /// змін (Count = 1 є). Рядок без жодного значення — лише MissingInputs, як доти (B66).
    /// </summary>
    /// <remarks>
    /// Мутація (локально): прибрати умову <c>AllMissingArgument</c> в оркестраторі — червоний (з'являється StepError).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-578")]
    public async Task Частковий_рядок_з_ARG_через_порожнє_поле_має_одну_проблему_MissingInputs()
    {
        var profile = await RunAsync("@Qty * 2", [5m, null], second: "1");

        Assert.Single(profile.MissingInputRows);
        Assert.Empty(profile.StepErrorRows);
        Assert.Equal(["Qty"], profile.MissingArgumentsOf(Assert.Single(profile.MissingInputRows)));

        // Рядок без жодного значення — лише MissingInputs (B66, як доти).
        var none = await RunAsync("@Qty * 2", [null, 3m]);
        Assert.Single(none.MissingInputRows);
        Assert.Empty(none.StepErrorRows);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядок_без_обовязкового_аргументу_ARG_теж_лишає_слід()
    {
        var profile = await RunAsync("@Qty * 2", [null, 3m]);

        Assert.Equal([new RejectedRow(TableInstance, 1, "R000", DocumentId, Methodology)], profile.MissingInputRows);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Усі_аргументи_є_сліду_немає()
    {
        var profile = await RunAsync("@Qty * 2", [1m, 2m]);

        Assert.Empty(profile.MissingInputRows);
    }

    /// <summary>
    /// Рядок без значення, але з усіма аргументами (гілка не обрана: <c>if(..., NULL)</c>) — не «бракує входів»: сліду
    /// <c>MissingInputs</c> немає, бо заповнювати нічого.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядок_без_значення_але_з_усіма_аргументами_сліду_не_дає()
    {
        var profile = await RunAsync("if(@Qty > 10, @Qty, NULL)", [1m, 20m]);

        Assert.Empty(profile.MissingInputRows);
    }

    /// <summary>
    /// B66 (doc 96: 64 <c>#VALUE</c> і 0 проблем): крок методики, що впав з помилкою, лишає ОДНУ проблему на рядок — перший
    /// крок і код; повтор того самого коду (формула й однойменний вихід) кількість кроків не множить.
    /// </summary>
    /// <remarks>
    /// Мутація: прибрати гілку <c>output.StepError</c> у <c>CalculationOrchestrator.ExecuteAsync</c> (або <c>StepError</c> у
    /// <c>GenericCalculationModule.ExecuteAsync</c>) — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Помилка_кроку_дає_одну_проблему_StepError_на_рядок()
    {
        var profile = await RunAsync("@Qty / \"abc\"", [5m, 7m]);

        Assert.Equal(2, profile.StepErrorRows.Count);
        var first = profile.StepErrorRows[0];
        Assert.Equal(new RejectedRow(TableInstance, 1, "R000", DocumentId, Methodology), first.Row);
        Assert.Equal("Total", first.StepCode);
        Assert.StartsWith("#", first.ErrorCode, StringComparison.Ordinal);
        Assert.NotEqual(TraceRecorder.NoValueError, first.ErrorCode);
        Assert.Equal(1, first.FailedSteps);
        Assert.Empty(profile.MissingInputRows);
    }

    /// <summary>
    /// B66: рядок без входів (<c>MissingInputs</c>) другої проблеми StepError не отримує — його <c>#ARG</c> лише наслідок
    /// відсутніх входів, дія та сама. Мутація: прибрати <c>else</c> перед гілкою StepError — тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядок_без_входів_не_дублюється_проблемою_StepError()
    {
        var profile = await RunAsync("@Qty * 2", [null, 3m]);

        Assert.Single(profile.MissingInputRows);
        Assert.Empty(profile.StepErrorRows);
    }

    /// <summary>
    /// B66 (F13 координатора 15.11): рядок із ПОВНИМ результатом і помилкою у формулі, яка до виходу не доходить
    /// (невикористана формула, як не імпортована формула бібліотеки чи гілка IF), проблеми StepError НЕ отримує — мета
    /// B66 назвати причину нуля/неповного результату, а не будь-який невдалий крок.
    /// </summary>
    /// <remarks>
    /// Мутація: рахувати StepError у <c>TraceRecorder.Failed</c> (будь-який невдалий крок), а не лише у
    /// <c>OutputFailed</c> — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Помилка_у_невикористаній_формулі_при_повному_результаті_StepError_не_дає()
    {
        var profile = await RunAsync("@Qty * 2", [5m, 7m], unused: "@Qty / \"abc\"");

        Assert.Equal(2, profile.Stats.Single().Rows);
        Assert.Empty(profile.StepErrorRows);
        Assert.Empty(profile.MissingInputRows);
    }

    /// <summary>
    /// B66: вихід без результату рахується і на <c>TraceLevel.Off</c> (трейс порожній), <c>#NULL</c> помилкою не є, повтор
    /// коду виходу (речовини) не множить кількість, а невдалий крок формули без виходу не рахується зовсім.
    /// Мутації: облік у <c>OutputFailed</c> лише за <c>RecordsFailures</c> — червоніє; облік у <c>Failed</c> — червоніє
    /// (FirstFailure стає «Rate»).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Облік_виходів_без_результату_не_залежить_від_рівня_трейсу()
    {
        var trace = new TraceRecorder(TraceLevel.Off);

        trace.Failed("Rate", "y", "#DIV/0");
        trace.OutputFailed("Out", TraceRecorder.NoValueError);
        trace.OutputFailed("Total", "#VALUE");
        trace.OutputFailed("Total", "#VALUE");
        trace.OutputFailed("Tons", "#ARG");

        Assert.Empty(trace.Steps);
        Assert.Equal(("Total", "#VALUE"), trace.FirstFailure);
        Assert.Equal(2, trace.FailedStepCount);
        Assert.False(trace.AllFailuresAreMissingArgument);
    }

    /// <summary>✎ b26: прапорець «усі невдалі виходи — лише #ARG» гасне від будь-якого іншого коду помилки.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Прапорець_усі_невдачі_ARG_гасне_від_іншого_коду()
    {
        var onlyArg = new TraceRecorder(TraceLevel.Off);
        onlyArg.OutputFailed("A", "#ARG");
        onlyArg.OutputFailed("B", "#ARG");
        Assert.True(onlyArg.AllFailuresAreMissingArgument);

        var mixed = new TraceRecorder(TraceLevel.Off);
        mixed.OutputFailed("A", "#ARG");
        mixed.OutputFailed("B", "#VALUE");
        Assert.False(mixed.AllFailuresAreMissingArgument);
    }

    /// <summary>
    /// ✎ integ-missing-inputs-optional AC-0/AC-2 (P-1203-MISSING-INPUTS-NOT-ERROR): рядок, де ВСІ місячні дані (псевдоніми
    /// редаговних колонок) порожні, - не проблема: ні MissingInputs, ні StepError; навіть коли порожній і тип (A). Рядок з
    /// даними й порожнім типом (AC-1) - проблема, як доти (блокує вимога методології Block, не ця перевірка).
    /// </summary>
    /// <remarks>Мутація (AC-4): у <c>CalculationOrchestrator.HasNoActivity</c> повернути <c>false</c> - тест червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Усі_місячні_дані_порожні_проблеми_немає_навіть_якщо_порожній_тип()
    {
        var profile = await RunAsync(
            "@Qty * @Type", [null, null, 5m, 5m], monthly: new Monthly(TypeByRow: [3m, null, 3m, null]));

        // Рядки 1 (дані порожні, тип є) і 2 (порожні й дані, і тип) - без сліду; рядок 4 (дані є, типу немає) - проблема.
        Assert.Equal([new RejectedRow(TableInstance, 4, "R003", DocumentId, Methodology)], profile.MissingInputRows);
        Assert.Empty(profile.StepErrorRows);
        Assert.Equal(["Type"], profile.MissingArgumentsOf(Assert.Single(profile.MissingInputRows)));
    }

    /// <summary>AC-3: місячні дані частково заповнені (одне поле з двох) - проблема лишається (необов'язкове попередження).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Місячні_дані_частково_заповнені_проблема_лишається()
    {
        var profile = await RunAsync(
            "@Qty + @Qty2", [5m, null, null], monthly: new Monthly(Qty2ByRow: [null, 4m, null]));

        // Рядок 1: Qty є, Qty2 немає; рядок 2: навпаки - обидва з проблемою; рядок 3: усе порожньо - без проблеми.
        Assert.Equal([1, 2], [.. profile.MissingInputRows.Select(r => r.RowNumber)]);
    }

    /// <summary>Таблиця без псевдонімів поводиться як доти (порожній вхід - проблема).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_псевдонімів_порожній_вхід_лишається_проблемою()
    {
        var profile = await RunAsync("@Qty * 2", [null, 3m]);

        Assert.Single(profile.MissingInputRows);
    }

    /// <summary>
    /// F245: period 2 of a project of quarters is April-June. The number of the period is not a month: the value of February is not an input of it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F245")]
    public async Task The_run_of_the_second_quarter_does_not_read_the_value_of_February()
    {
        // With the value of February the row would have a result and nothing would be missing.
        var profile = await RunAsync("@Qty * 2", [5m], monthly: new Monthly(
            Key: 202602, Dates: new PeriodBounds(new DateOnly(2026, 4, 1), new DateOnly(2026, 6, 30))));

        Assert.Equal(["Qty"], profile.MissingArgumentsOf(Assert.Single(profile.MissingInputRows)));
    }

    /// <param name="TypeByRow">Values of the column without a month.</param>
    /// <param name="Qty2ByRow">Values of the second month column.</param>
    /// <param name="Key">The period; its month columns are those of the month with the same number.</param>
    /// <param name="Dates">Its dates; <c>null</c> - January.</param>
    private sealed record Monthly(
        decimal?[]? TypeByRow = null, decimal?[]? Qty2ByRow = null, int Key = Period, PeriodBounds? Dates = null);

    private const int TypeColumn = 13;
    private const int Qty2Column = 14;

    private static async Task<ModuleProfile> RunAsync(
        string expression, decimal?[] qtyByRow, string? unused = null, string? second = null, Monthly? monthly = null)
    {
        using var provider = Arrange(expression, qtyByRow, unused, second, monthly);
        var orchestrator = new CalculationOrchestrator(
            provider.GetRequiredService<MethodologyResolver>(),
            provider.GetRequiredService<IPeriodStore>(),
            provider.GetRequiredService<IServiceScopeFactory>());

        return await orchestrator.RunAsync(
            calculationRunId: 1,
            DocumentId,
            new PeriodKey(monthly?.Key ?? Period),
            [new CalculationBindingRef(TableInstance, Methodology)],
            NoOpProgress.Instance,
            CancellationToken.None);
    }

    private static ServiceProvider Arrange(
        string expression, decimal?[] qtyByRow, string? unused = null, string? second = null, Monthly? monthly = null)
    {
        var store = Substitute.For<IMethodologyStore>();
        var periods = Substitute.For<IPeriodStore>();

        var formula = new MethodologyFormula(Version, EcrCode.Create("Total"), expression);
        formula.SetEvaluationOrder(1);

        store.GetPublishedVersionsAsync(Methodology, Arg.Any<CancellationToken>())
             .Returns([PublishedVersion(Methodology, Version)]);
        store.GetRulesAsync(Version, Arg.Any<CancellationToken>())
             .Returns([new MethodologyRule(Version, EcrCode.Create("RULE"), $$"""{"{{FuelColumn}}":"Gas"}""", priority: 10)]);
        // B66: формула, яка до виходу не доходить (виходом є лише Total).
        MethodologyFormula[] formulas = [formula];
        if (unused is not null)
        {
            var extra = new MethodologyFormula(Version, EcrCode.Create("Unused"), unused);
            extra.SetEvaluationOrder(2);
            formulas = [formula, extra];
        }

        // ✎ D-578: другий вихід (Count), що не читає Qty, — рядок дає частину виходів.
        MethodologyOutput[] outputs = [new MethodologyOutput(Version, EcrCode.Create("Total"), unitId: 1)];
        if (second is not null)
        {
            var count = new MethodologyFormula(Version, EcrCode.Create("Count"), second);
            count.SetEvaluationOrder(3);
            formulas = [.. formulas, count];
            outputs = [.. outputs, new MethodologyOutput(Version, EcrCode.Create("Count"), unitId: 1)];
        }

        store.GetFormulasAsync(Version, Arg.Any<CancellationToken>()).Returns(formulas);
        store.GetSubstancesAsync(Version, Arg.Any<CancellationToken>()).Returns([]);
        store.GetOutputsAsync(Version, Arg.Any<CancellationToken>()).Returns(outputs);

        periods.FindPeriodBoundsAsync(DocumentId, monthly?.Key ?? Period, Arg.Any<CancellationToken>())
               .Returns(monthly?.Dates ?? new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(TableInstance, DocumentId, 3, TemplateVersion, monthly?.Key ?? Period));
        var rowIds = new Dictionary<string, long>();
        var records = new List<CellRecord>();
        for (var i = 0; i < qtyByRow.Length; i++)
        {
            rowIds[$"R{i:000}"] = 1000 + i;
            records.Add(new CellRecord(
                new CellAddress(new PeriodKey(monthly?.Key ?? Period), 1000 + i, FuelColumn),
                TableDefId: 3,
                new CellValueData { ValueString = "Gas" }));
            if (monthly?.TypeByRow is { } types && types[i] is { } typeValue)
            {
                records.Add(new CellRecord(
                    new CellAddress(new PeriodKey(monthly?.Key ?? Period), 1000 + i, TypeColumn), TableDefId: 3, new CellValueData { ValueNumeric = typeValue }));
            }

            if (monthly?.Qty2ByRow is { } qty2s && qty2s[i] is { } qty2)
            {
                records.Add(new CellRecord(
                    new CellAddress(new PeriodKey(monthly?.Key ?? Period), 1000 + i, Qty2Column), TableDefId: 3, new CellValueData { ValueNumeric = qty2 }));
            }

            if (qtyByRow[i] is { } qty)
            {
                records.Add(new CellRecord(
                    new CellAddress(new PeriodKey(monthly?.Key ?? Period), 1000 + i, QtyColumn),
                    TableDefId: 3,
                    new CellValueData { ValueNumeric = qty }));
            }
        }

        rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(rowIds);

        var cells = Substitute.For<ICellStore>();
        cells.ReadSliceAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(records);

        var metadata = Substitute.For<IMetadataCache>();
        var columns = new Dictionary<int, ColumnDef>
        {
            [FuelColumn] = Column("Fuel", 0, CellDataType.String),
            [QtyColumn] = Column(monthly is null ? "Qty" : $"Qty_M{monthly.Key % 100:00}", 1, CellDataType.Decimal),
        };
        var aliases = new List<MonthInputAlias>();
        if (monthly is not null)
        {
            // Місячні дані - псевдоніми редаговних колонок (конфігурація шаблону): @Qty (+ @Qty2) за місяць 1.
            aliases.Add(new MonthInputAlias(3, "Qty", (byte)(monthly.Key % 100), QtyColumn));
            if (monthly.Qty2ByRow is not null)
            {
                columns[Qty2Column] = Column("Qty2_M01", 3, CellDataType.Decimal);
                aliases.Add(new MonthInputAlias(3, "Qty2", 1, Qty2Column));
            }

            if (monthly.TypeByRow is not null)
            {
                columns[TypeColumn] = Column("Type", 2, CellDataType.Decimal);
            }
        }

        metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(
                TemplateVersion, 0, [], columns, new Dictionary<(int TableDefId, string RowKey), RowDef>())
            {
                MonthInputAliases = aliases.Count == 0
                    ? new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>()
                    : new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>> { [(3, (monthly?.Key ?? Period) % 100)] = aliases },
            });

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

    private static ColumnDef Column(string code, int ordinal, CellDataType type)
        => new(
            tableDefId: 3,
            EcrCode.Create(code),
            new LocalizedText(new Dictionary<string, string> { ["en"] = code }),
            ordinal,
            type);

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
