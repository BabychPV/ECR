using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions;
using Ecr.Scripting;

namespace Ecr.Calculations;

/// <summary>
/// Модуль рівня 3 для «транспонованих» методологій (HSE400): набір аргументів — КОЛОНКА МІСЯЦЯ, а не рядок.
/// </summary>
/// <remarks>
/// <para>
/// Таблиці «місяці в колонках» (<see cref="TableLayoutKind.MonthsInColumns"/>, колонки з
/// <see cref="ColumnDef.IsMonthColumn"/> і <see cref="ColumnDef.MonthNumber"/> 1..12) одного аркуша документа
/// читаються разом. Для кожного місяця комірки рядків-входів стають аргументами
/// <c>GCV.&lt;простір&gt;_&lt;таблиця&gt;_&lt;RowKey&gt;</c> (і те саме з <c>GCV_</c>), формули версії рахує
/// той самий <see cref="GenericCalculationModule"/> (рушій, константи, трейс, маскування — без другої
/// семантики), а результат формули <c>&lt;простір&gt;_&lt;таблиця&gt;_&lt;X&gt;</c> лягає в рядок
/// <c>F_&lt;X&gt;</c> тієї таблиці з кодом виходу = код колонки місяця.
/// </para>
/// <para>
/// ⛔ Рядок <c>F_…</c> ніколи не читається як аргумент, а в рядок-вхід ніколи не пишеться результат: код входу й
/// виходу в HSE400 збігаються (<c>Nitrogen</c>), і без префікса формула читала б власний результат.
/// </para>
/// <para>
/// ⛔ Місяць без жодної введеної комірки пропускається цілком — без результатів і без кроків-помилок.
/// Замасковане в нуль значення (<c>Legacy</c>, ділення на нуль) і все, що від нього залежить через
/// <c>!Формула</c>, у результат НЕ потрапляє: порожня комірка з кроком-причиною, а не нуль.
/// </para>
/// <para>
/// ⛔ Виняток — правило старої системи «нульова молекулярна вага»: якщо рядок-«запобіжник» таблиці (роль
/// <see cref="RowCalculationRole.CalculatedZeroesTable"/> у даних шаблону) в місяці дорівнює рівно нулю, УСІ рядки <c>F_…</c> цієї таблиці в цьому місяці — нуль (і замасковані теж),
/// без кроків-помилок. Стара система (<c>CalculationBaseAdv.Advanced</c>, CalculationBaseAdv.cs:292–301) так
/// обриває розрахунок частини HSE400, щойно результат з <c>MolecularWeight</c> у ключі дорівнює «0», і звіт
/// HSE400.Year показує нулі на весь місяць без вводу. Правило діє лише в цьому модулі (рівень <c>Module</c>), а не в
/// семантиці виразів.
/// </para>
/// <para>
/// ✎ MS Етап 7: внутрішній модуль обирає <see cref="MethodologyDescriptor.Engine"/> — <c>Formulas</c> рахує
/// <see cref="GenericCalculationModule"/>, <c>Script</c> — <see cref="ScriptCalculationModule"/>. Для скрипта «формули»
/// модуля — верхні <c>output</c> і <c>visible var</c> (код = ім'я, одиниця з оголошення), залежності — з
/// <c>CompiledScript.StepDependencies</c>, аргументи читаються як <c>row.GCV_&lt;простір&gt;_&lt;таблиця&gt;_&lt;рядок&gt;</c>.
/// Маскування, зараження, правило нульової молекулярної ваги й порожній місяць — спільний код нижче, один на обидва рушії.
/// </para>
/// <para>
/// У БД модуль не пише (D-69): результати повертаються оркестратору, запис робить
/// <see cref="CalculationOutputWriter"/> у <c>calc.CalculationResult</c>.
/// </para>
/// </remarks>
public sealed partial class MonthColumnArgumentsModule : ICalculationModule
{
    /// <summary>Код безрозмірної одиниці — запасна одиниця результату.</summary>
    private const string DimensionlessUnitCode = "one";

    /// <summary>The runs of this module name one column for a result, so the table of a result is not asked for.</summary>
    private const int AnyTable = 0;

    private readonly GenericCalculationModule _inner;
    private readonly ScriptCalculationModule? _script;
    private readonly IUnitCatalog _unitCatalog;
    private readonly ICellStore _cells;
    private readonly IMetadataCache _metadata;
    private readonly IRowStore _rows;
    private readonly IMonthColumnRouter? _router;

    private readonly ConcurrentDictionary<(long DocumentId, int PeriodKey), Lazy<Task<IReadOnlyList<TableInstanceRef>>>> _instances = new();
    private readonly ConcurrentDictionary<(int VersionId, MethodologyEngine Engine, object? Script, long DocumentId, int PeriodKey, long SheetCopy), Lazy<Task<SheetRun>>> _runs = new();

    /// <summary>Створює модуль; залежності рушія — ті самі, що в <see cref="GenericCalculationModule"/>.</summary>
    public MonthColumnArgumentsModule(
        IFormulaEngine formulaEngine,
        IMethodologyStore methodologies,
        ConstantResolver constants,
        CalendarContext calendar,
        IUnitCatalog unitCatalog,
        IPeriodStore periods,
        ICalculationBindingStore bindingStore,
        ICellStore cells,
        IMetadataCache metadata,
        IRowStore rows,
        IRegistryStore? registryStore = null,
        IRegistrySnapshotLoader? registryLoader = null,
        IMonthColumnRouter? monthRouter = null,
        ScriptCalculationModule? scriptModule = null)
    {
        ArgumentNullException.ThrowIfNull(unitCatalog);
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(rows);

        _inner = new GenericCalculationModule(
            formulaEngine, methodologies, constants, calendar, unitCatalog, periods, bindingStore, registryStore, registryLoader);
        _script = scriptModule;
        _unitCatalog = unitCatalog;
        _cells = cells;
        _metadata = metadata;
        _rows = rows;
        _router = monthRouter;
    }

    [GeneratedRegex(@"!([A-Za-z][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex FormulaReferenceRegex();

    /// <summary>
    /// PSS-08: кеш читань фази методологій поточного виклику оркестратора; <c>null</c> — кожне читання йде в сховище
    /// (перегляд, паритет, тести модуля). Ставить оркестратор на екземпляр зі scope гілки.
    /// </summary>
    internal MethodologyPhaseReadCache? PhaseReads { get; set; }

    /// <inheritdoc />
    public string Code => "month-columns";

    /// <inheritdoc />
    public CalculationLevel Level => CalculationLevel.Module;

    /// <inheritdoc />
    public bool CanHandle(MethodologyDescriptor methodology)
    {
        ArgumentNullException.ThrowIfNull(methodology);
        return methodology.Level == CalculationLevel.Module;
    }

    /// <inheritdoc />
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology, long documentId, PeriodKey periodKey, CancellationToken ct)
        => PrepareAsync(methodology, documentId, periodKey, registries: null, ct);

    /// <inheritdoc />
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology,
        long documentId,
        PeriodKey periodKey,
        RegistrySnapshotCache? registries,
        CancellationToken ct)
        => methodology.Engine == MethodologyEngine.Script
            ? PrepareScriptAsync(methodology, documentId, periodKey, registries, ct)
            : _inner.PrepareAsync(methodology, documentId, periodKey, registries, ct);

    /// <summary>
    /// Підготовка версії-скрипта з ЯВНИМ текстом (паритет, MS план §8.4): текст не з бази, а з параметра, бібліотеки-тіні
    /// дозволені. Для чинного шляху — <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, RegistrySnapshotCache?, CancellationToken)"/>.
    /// </summary>
    /// <param name="methodology">Дескриптор з <c>Engine = Script</c>.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="registries">Знімок довідників, спільний із іншим шляхом порівняння.</param>
    /// <param name="options">Текст скрипта й дозвіл на тіньові бібліотеки.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<CalculationBindingContext> PrepareScriptAsync(
        MethodologyDescriptor methodology,
        long documentId,
        PeriodKey periodKey,
        RegistrySnapshotCache? registries,
        ScriptPrepareOptions? options,
        CancellationToken ct)
    {
        var script = RequireScriptModule(methodology);
        var binding = await script.PrepareAsync(methodology, documentId, periodKey, registries, options, ct).ConfigureAwait(false);
        return binding with { StepDependencies = binding.Script?.StepDependencies };
    }

    private Task<CalculationBindingContext> PrepareScriptAsync(
        MethodologyDescriptor methodology,
        long documentId,
        PeriodKey periodKey,
        RegistrySnapshotCache? registries,
        CancellationToken ct)
        => PrepareScriptAsync(methodology, documentId, periodKey, registries, options: null, ct);

    private ScriptCalculationModule RequireScriptModule(MethodologyDescriptor methodology)
        => _script ?? throw new Domain.Abstractions.DomainException(
            "ECR-CALC-0422",
            $"Для версії-скрипта {methodology.Code} рівня {methodology.Level} немає модуля скрипта.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.noModule",
                ["code"] = methodology.Code,
                ["level"] = $"{methodology.Level}",
            });

    /// <inheritdoc />
    public async Task<CalculationOutput> ExecuteAsync(CalculationInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var context = await PrepareAsync(input.Methodology, input.DocumentId, input.PeriodKey, ct).ConfigureAwait(false);
        return await ExecuteAsync(context, input, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Оркестратор кличе метод раз на РЯДОК прив'язаної таблиці. Аркуш рахується один раз (перший виклик), далі
    /// кожен рядок <c>F_…</c> отримує свої значення всіх місяців, а рядок-вхід — порожній результат.
    /// </remarks>
    public async Task<CalculationOutput> ExecuteAsync(
        CalculationBindingContext binding, CalculationInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(input);

        if (binding.Methodology.MethodologyVersionId != input.Methodology.MethodologyVersionId
            || binding.DocumentId != input.DocumentId
            || binding.PeriodKey != input.PeriodKey)
        {
            throw new ArgumentException(
                $"Binding context (version {binding.Methodology.MethodologyVersionId}, document "
                + $"{binding.DocumentId}, period {binding.PeriodKey.Value}) does not match the row "
                + $"(version {input.Methodology.MethodologyVersionId}, document {input.DocumentId}, "
                + $"period {input.PeriodKey.Value}).",
                nameof(binding));
        }

        var instances = await _instances
            .GetOrAdd(
                (input.DocumentId, input.PeriodKey.Value),
                _ => new Lazy<Task<IReadOnlyList<TableInstanceRef>>>(
                    () => PhaseReads is { } reads
                        ? reads.DocumentInstancesAsync(
                            input.DocumentId, input.PeriodKey, () => _rows.GetTableInstancesAsync(input.DocumentId, input.PeriodKey, ct))
                        : _rows.GetTableInstancesAsync(input.DocumentId, input.PeriodKey, ct)))
            .Value.ConfigureAwait(false);

        var own = instances.FirstOrDefault(i => i.TableInstanceId == input.TableInstanceId)
            ?? throw NotMonthColumnTable(binding.Methodology, input.TableInstanceId);

        var run = await _runs
            .GetOrAdd(
                // ⚠ Рушій і скомпільований скрипт — у ключі: паритет (ParityComparer) ганяє ОБИДВА рушії однієї версії в одному
                // scope, і перевірка іншого тексту скрипта не повинна віддати закешований прогін попереднього.
                (binding.Methodology.MethodologyVersionId, binding.Methodology.Engine, binding.Script, input.DocumentId,
                    input.PeriodKey.Value, own.SheetCopyId ?? 0),
                _ => new Lazy<Task<SheetRun>>(() => ComputeAsync(
                    binding, input, [.. instances.Where(i => i.SheetCopyId == own.SheetCopyId)], ct)))
            .Value.ConfigureAwait(false);

        if (!run.Tables.Contains(input.TableInstanceId))
        {
            throw NotMonthColumnTable(binding.Methodology, input.TableInstanceId);
        }

        return input.SourceRowKey is { } rowKey && run.Outputs.TryGetValue((input.TableInstanceId, rowKey), out var output)
            ? output
            : new CalculationOutput(input.DocumentId, input.SourceRowKey, [], [], null, input.TableInstanceId);
    }

    private static Domain.Abstractions.DomainException NotMonthColumnTable(MethodologyDescriptor methodology, long tableInstanceId)
        => new(
            "ECR-CALC-0422",
            $"Методологія {methodology.Code} рівня {methodology.Level} прив'язана до таблиці {tableInstanceId}, "
            + "яка не є таблицею «місяці в колонках».",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.noModule",
                ["code"] = methodology.Code,
                ["level"] = $"{methodology.Level}",
            });

    private async Task<SheetRun> ComputeAsync(
        CalculationBindingContext binding,
        CalculationInput input,
        IReadOnlyList<TableInstanceRef> group,
        CancellationToken ct)
    {
        var isScriptAsOf = binding.Methodology.Engine == MethodologyEngine.Script && binding.Script?.RegistryAsOf is not null;
        var tables = await LoadTablesAsync(group, input.PeriodKey, isScriptAsOf, ct).ConfigureAwait(false);
        var catalog = await _unitCatalog.GetAsync(ct).ConfigureAwait(false);
        var dimensionless = catalog.Units.TryGetValue(DimensionlessUnitCode, out var one) ? one.Id : (int?)null;
        var isScript = binding.Methodology.Engine == MethodologyEngine.Script && binding.Script is not null;
        var steps = isScript ? ScriptSteps(binding.Script!, catalog, dimensionless) : FormulaSteps(binding.Formulas);
        var targets = MapFormulas(steps, tables);
        var namespaces = Namespaces(targets);
        var dependencies = isScript
            ? ScriptDependencies(binding)
            : binding.Formulas.ToDictionary(
                f => f.Code,
                f => FormulaReferenceRegex().Matches(f.Expression).Select(m => m.Groups[1].Value).ToList(),
                StringComparer.OrdinalIgnoreCase);
        ICalculationModule inner = isScript ? RequireScriptModule(binding.Methodology) : _inner;

        // ⚠ `Off` не пише кроків, а без кроку маскування не відрізнити замаскований нуль від справжнього.
        // Тому рушій іде на `ErrorsOnly`, а кроки назовні не віддаються — рівень версії дотримано.
        var silent = binding.Methodology.TraceLevel == TraceLevel.Off;
        var descriptor = silent ? binding.Methodology with { TraceLevel = TraceLevel.ErrorsOnly } : binding.Methodology;

        var rows = new Dictionary<(long TableInstanceId, string RowKey), RowResult>();

        foreach (var month in tables.SelectMany(t => t.MonthColumns.Keys).Distinct().Order())
        {
            var arguments = new List<CalculationArgument>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var filled = new HashSet<long>();
            foreach (var table in tables)
            {
                if (!table.Inputs.TryGetValue(month, out var cells))
                {
                    continue;
                }

                var column = table.MonthColumns[month];
                foreach (var (rowKey, value) in cells)
                {
                    // ✎ SGF AC-5: місяць лише з датою (без жодного вводу) лишається порожнім — як до лінії.
                    if (value.ValueNumeric is not null || !string.IsNullOrWhiteSpace(value.ValueString))
                    {
                        filled.Add(table.Instance.TableInstanceId);
                    }

                    foreach (var ns in namespaces(table))
                    {
                        foreach (var name in (string[])[$"GCV.{ns}_{table.Code}_{rowKey}", $"GCV_{ns}_{table.Code}_{rowKey}"])
                        {
                            if (names.Add(name))
                            {
                                // ✎ SGF AC-5 (огляд b13, F1-3): дата Date-комірки місяця — і в аргументі GCV (для
                                // `registry as of row.GCV_…` скрипта); рушій формул її не читає.
                                arguments.Add(new CalculationArgument(
                                    name, value.ValueNumeric, value.ValueNumeric is null ? value.ValueString : null,
                                    value.ValueUnitId ?? column.UnitId, ValueDate: value.ValueDate));
                            }
                        }
                    }
                }
            }

            // ⛔ Порожній місяць: ні результатів, ні кроків-помилок (`#ARG` на кожну формулу був би шумом).
            if (filled.Count == 0)
            {
                continue;
            }

            var outputs = new List<MethodologyOutput>();
            var scales = new Dictionary<string, byte?>(StringComparer.OrdinalIgnoreCase);
            var columnUnits = new List<OutputColumnUnit>();
            var noUnit = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
            {
                if (!target.Table.MonthColumns.TryGetValue(month, out var column))
                {
                    continue;
                }

                if (target.Formula.BadUnit
                    || (target.Formula.OutputUnitId ?? column.UnitId ?? dimensionless) is not { } unitId)
                {
                    noUnit.Add(target.Formula.Code);
                    continue;
                }

                outputs.Add(new MethodologyOutput(
                    binding.Methodology.MethodologyVersionId, EcrCode.Create(target.Formula.Code), unitId));
                scales[target.Formula.Code] = column.Scale;
                if (column.UnitId is { } columnUnitId)
                {
                    columnUnits.Add(new OutputColumnUnit(target.Formula.Code, AnyTable, columnUnitId));
                }
            }

            var units = Application.Calculations.OutputColumnUnits.Of(columnUnits, catalog);

            var result = await inner.ExecuteAsync(
                    binding with { Methodology = descriptor, Outputs = outputs, OutputScales = scales, OutputUnits = units },
                    new CalculationInput(
                        descriptor, input.DocumentId, input.TableInstanceId, input.PeriodKey,
                        MonthKey(month), arguments)
                    {
                        TableDefId = AnyTable,
                    },
                    ct)
                .ConfigureAwait(false);

            Collect(result, targets, month, filled, noUnit, dependencies, silent, outputs, units, rows);
        }

        return new SheetRun(
            [.. tables.Select(t => t.Instance.TableInstanceId)],
            rows.ToDictionary(
                r => r.Key,
                r => new CalculationOutput(
                    input.DocumentId,
                    r.Key.RowKey,
                    r.Value.Values,
                    [.. r.Value.Steps.Select((s, i) => s with { StepOrder = i + 1 })],
                    null,
                    r.Key.TableInstanceId)));
    }

    /// <summary>Розкладає результат одного місяця по рядках <c>F_…</c>.</summary>
    private static void Collect(
        CalculationOutput result,
        IReadOnlyList<FormulaTarget> targets,
        int month,
        HashSet<long> filled,
        HashSet<string> noUnit,
        Dictionary<string, List<string>> dependencies,
        bool silent,
        IReadOnlyList<MethodologyOutput> outputs,
        Application.Calculations.OutputColumnUnits? units,
        Dictionary<(long TableInstanceId, string RowKey), RowResult> rows)
    {
        var firstStep = new Dictionary<string, CalculationTraceStep>(StringComparer.OrdinalIgnoreCase);
        var masked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in result.Trace)
        {
            firstStep.TryAdd(step.StepCode, step);
            if (step.Masked != MaskedZeroReason.None)
            {
                masked.Add(step.StepCode);
            }
        }

        // ⛔ Нуль, що виріс із замаскованого ділення на нуль, — не результат: залежні формули теж порожні.
        var tainted = new HashSet<string>(masked, StringComparer.OrdinalIgnoreCase);
        for (var grown = true; grown;)
        {
            grown = false;
            foreach (var (code, references) in dependencies)
            {
                if (!tainted.Contains(code) && references.Any(tainted.Contains))
                {
                    grown = tainted.Add(code);
                }
            }
        }

        var zeroTables = ZeroMolecularWeightTables(result, targets, tainted);

        foreach (var target in targets)
        {
            if (!target.Table.MonthColumns.TryGetValue(month, out var column))
            {
                continue;
            }

            var key = (target.Table.Instance.TableInstanceId, target.RowKey);
            if (!rows.TryGetValue(key, out var row))
            {
                rows[key] = row = new RowResult([], []);
            }

            var code = target.Formula.Code;

            // ⛔ Нульова молекулярна вага: уся таблиця місяця — нуль, як у старій системі; кроків-помилок немає.
            if (zeroTables.Contains(target.Table.Instance.TableInstanceId))
            {
                if (outputs.FirstOrDefault(o => string.Equals(o.Code, code, StringComparison.OrdinalIgnoreCase))
                    is { } declared)
                {
                    row.Values.Add(new CalculationOutputValue(
                        declared.MethodologyVersionId, null, column.Code, 0m,
                        units?.UnitFor(AnyTable, code, declared.UnitId) ?? declared.UnitId));
                }

                continue;
            }

            var broken = tainted.Contains(code) || noUnit.Contains(code);
            if (!broken)
            {
                row.Values.AddRange(result.Values
                    .Where(v => string.Equals(v.OutputCode, code, StringComparison.OrdinalIgnoreCase))
                    .Select(v => v with { OutputCode = column.Code }));
            }

            if (silent)
            {
                continue;
            }

            firstStep.TryGetValue(code, out var recorded);
            var failure = broken || recorded is { TraceJson: not null };

            // Таблиця без жодного входу цього місяця: її невдалі формули — шум порожнього місяця, а не помилка.
            if (failure && !filled.Contains(target.Table.Instance.TableInstanceId))
            {
                continue;
            }

            if (broken && recorded is not { Masked: not MaskedZeroReason.None } and not { TraceJson: not null })
            {
                recorded = new CalculationTraceStep(
                    0,
                    code,
                    target.Formula.Expression,
                    null,
                    noUnit.Contains(code) ? ExpressionErrors.BadUnit : ExpressionErrors.DivideByZero);
            }

            if (recorded is not null)
            {
                row.Steps.Add(recorded with { StepCode = column.Code });
            }
        }
    }

    /// <summary>
    /// Таблиці, у яких рядок-«запобіжник» (<see cref="RowCalculationRole.CalculatedZeroesTable"/>) цього місяця пораховано рівно
    /// в нуль (не замаскований). ✎ огляд L #1286: роль — дані шаблону, не ім'я цілі в коді.
    /// </summary>
    private static HashSet<long> ZeroMolecularWeightTables(
        CalculationOutput result, IReadOnlyList<FormulaTarget> targets, HashSet<string> tainted)
    {
        var zero = new HashSet<long>();
        foreach (var target in targets)
        {
            if (!target.Table.ZeroesTableRows.Contains(target.RowKey)
                || tainted.Contains(target.Formula.Code))
            {
                continue;
            }

            var values = result.Values
                .Where(v => string.Equals(v.OutputCode, target.Formula.Code, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (values.Count > 0 && values.All(v => v.Value == 0m))
            {
                zero.Add(target.Table.Instance.TableInstanceId);
            }
        }

        return zero;
    }

    private async Task<List<MonthTable>> LoadTablesAsync(
        IReadOnlyList<TableInstanceRef> group, PeriodKey periodKey, bool withDates, CancellationToken ct)
    {
        var tables = new List<MonthTable>();

        // B80 N0: місячний проєкт з маршрутизованим зберіганням (Q-17, D-474) — зріз періоду m уже містить ввід УСІХ
        // місяців з періодів-власників. Прогін періоду m рахує лише місяці, якими цей період володіє (місяць m), інакше
        // кожен місяць року рахувався б у кожному періоді (дублі для читачів, свіжість місяця не своя). Той самий
        // роутер і ті самі екземпляри, що й у MonthRoutedCellStore; річний проєкт і копії аркушів — без змін.
        var routed = _router is null || group.Count == 0
            ? new Dictionary<long, MonthRoutingInstance>()
            : await _router
                .ResolveInstancesAsync([.. group.Select(i => i.TableInstanceId)], periodKey, ct)
                .ConfigureAwait(false);

        foreach (var instance in group)
        {
            var snapshot = await _metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
            var definition = TemplateStructureIndex.For(snapshot).Table(instance.TableDefId);
            if (definition is null || definition.IsDeleted || definition.LayoutKind != TableLayoutKind.MonthsInColumns)
            {
                continue;
            }

            var monthColumns = new Dictionary<int, ColumnDef>();
            foreach (var column in definition.Columns)
            {
                if (!column.IsDeleted && column.IsMonthColumn && column.MonthNumber is >= 1 and <= 12)
                {
                    monthColumns.TryAdd(column.MonthNumber.Value, column);
                }
            }

            if (monthColumns.Count == 0)
            {
                continue;
            }

            if (routed.TryGetValue(instance.TableInstanceId, out var routing))
            {
                await KeepOwnMonthsAsync(routing, definition, monthColumns, ct).ConfigureAwait(false);
            }

            // ✎ PSS-08: у прогоні оркестратора — з кешу виклику (раз на екземпляр, а не на кожну прив'язку рівня Module).
            var tableInstanceId = instance.TableInstanceId;
            var reads = PhaseReads;
            var rowIds = reads is null
                ? await _rows.GetRowIdsAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false)
                : await reads.RowIdsAsync(tableInstanceId, periodKey, () => _rows.GetRowIdsAsync(tableInstanceId, periodKey, ct)).ConfigureAwait(false);
            var slice = reads is null
                ? await _cells.ReadSliceAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false)
                : await reads.SliceAsync(tableInstanceId, periodKey, () => _cells.ReadSliceAsync(tableInstanceId, periodKey, ct)).ConfigureAwait(false);

            // ✎ no-hardcode PR11: розрахункові рядки — роль рядка в даних шаблону; ключ словника — ціль формули (повний ключ
            // або однозначне коротке ім'я, MonthColumnCalculatedRows.Targets).
            // integ-source-doc-reader-generic: the short target is the row's CalculationTarget (data), not derived from the key.
            var calculatedTargets = MonthColumnCalculatedRows.TargetsOf(definition);
            var present = new List<(string Key, string? Target)>();
            var inputRows = new Dictionary<long, string>();
            foreach (var (rowKey, rowId) in rowIds)
            {
                if (calculatedTargets.TryGetValue(rowKey, out var target))
                {
                    present.Add((rowKey, target));
                }
                else
                {
                    inputRows[rowId] = rowKey;
                }
            }

            var calculated = MonthColumnCalculatedRows.Targets(present);

            var monthByColumn = monthColumns.ToDictionary(c => c.Value.Id, c => c.Key);
            var inputs = new Dictionary<int, List<(string RowKey, CellValueData Value)>>();
            foreach (var cell in slice)
            {
                if (!monthByColumn.TryGetValue(cell.Address.ColumnDefId, out var month)
                    || !inputRows.TryGetValue(cell.Address.TableRowId, out var rowKey)
                    || (cell.Value.ValueNumeric is null && string.IsNullOrWhiteSpace(cell.Value.ValueString)
                        // ✎ SGF AC-5: Date-комірка — вхід лише скрипта з `registry as of` (інакше як до лінії, F1-2).
                        && (!withDates || cell.Value.ValueDate is null)))
                {
                    continue;
                }

                if (!inputs.TryGetValue(month, out var list))
                {
                    inputs[month] = list = [];
                }

                list.Add((rowKey, cell.Value));
            }

            tables.Add(new MonthTable(
                instance, definition.Code, monthColumns, calculated, inputs,
                new HashSet<string>(MonthColumnCalculatedRows.ZeroesTableKeysOf(definition), StringComparer.OrdinalIgnoreCase)));
        }

        return tables;
    }

    /// <summary>
    /// B80 N0: прибирає з таблиці місяці, чиїм власником є інший період (<see cref="IMonthColumnRouter.ForeignColumnsAsync"/>):
    /// їх ввід лишається поза аргументами, а результат — поза прогоном цього періоду.
    /// </summary>
    private async Task KeepOwnMonthsAsync(
        MonthRoutingInstance routing, TableDef definition, Dictionary<int, ColumnDef> monthColumns, CancellationToken ct)
    {
        if (!_router!.AppliesToTable(definition))
        {
            return;
        }

        var foreign = await _router
            .ForeignColumnsAsync(routing.Document, definition, routing.PeriodKey, ct)
            .ConfigureAwait(false);
        foreach (var column in foreign.Select(f => f.Column))
        {
            if (column.MonthNumber is { } month
                && monthColumns.TryGetValue(month, out var own)
                && own.Id == column.Id)
            {
                monthColumns.Remove(month);
            }
        }
    }

    /// <summary>
    /// Формула <c>&lt;простір&gt;_&lt;таблиця&gt;_&lt;X&gt;</c> → розрахунковий рядок таблиці з ціллю <c>X</c>
    /// (<see cref="RowDef.CalculationTarget"/>); формула без такого рядка — проміжна (<c>Common_LHV0_*</c>).
    /// </summary>
    private static List<FormulaTarget> MapFormulas(IReadOnlyList<ModuleStep> formulas, List<MonthTable> tables)
    {
        var targets = new List<FormulaTarget>();
        var byLength = tables.OrderByDescending(t => t.Code.Length).ToList();
        foreach (var formula in formulas)
        {
            foreach (var table in byLength)
            {
                var index = formula.Code.IndexOf($"_{table.Code}_", StringComparison.OrdinalIgnoreCase);
                if (index <= 0)
                {
                    continue;
                }

                var rest = formula.Code[(index + table.Code.Length + 2)..];
                if (rest.Length > 0 && table.CalculatedRows.TryGetValue(rest, out var rowKey))
                {
                    targets.Add(new FormulaTarget(formula, table, rowKey, formula.Code[..index]));
                }

                break;
            }
        }

        return targets;
    }

    /// <summary>Простори імен аргументів таблиці: з її формул, а якщо їх немає — з формул сусідніх таблиць.</summary>
    private static Func<MonthTable, IReadOnlyList<string>> Namespaces(List<FormulaTarget> targets)
    {
        var all = targets.Select(t => t.Namespace).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var own = targets
            .GroupBy(t => t.Table.Instance.TableInstanceId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(t => t.Namespace).Distinct(StringComparer.OrdinalIgnoreCase)]);

        return table => own.TryGetValue(table.Instance.TableInstanceId, out var list) ? list : all;
    }

    private static List<ModuleStep> FormulaSteps(IReadOnlyList<MethodologyFormula> formulas)
        => [.. formulas.Select(f => new ModuleStep(f.Code, f.Expression, f.OutputUnitId))];

    /// <summary>
    /// «Формули» модуля для скрипта: верхні <c>output</c> і <c>visible var</c> за порядком тексту; одиниця — з оголошення.
    /// Безрозмірна <c>one</c> означає «одиниця колонки місяця, а без неї — безрозмірна», як у формули без одиниці
    /// (HSE400 не задає одиниць формулам).
    /// </summary>
    private static List<ModuleStep> ScriptSteps(CompiledScript script, UnitCatalogSnapshot catalog, int? dimensionless)
    {
        var steps = new List<ModuleStep>();
        foreach (var statement in script.Statements)
        {
            var (code, unit, text) = statement switch
            {
                OutputStatement o => (o.Code, o.UnitCode, o.SourceText),
                VarStatement { IsVisible: true, UnitCode: { } u } v => (v.Name, u, v.SourceText),
                _ => (null, null, null),
            };
            if (code is null || unit is null)
            {
                continue;
            }

            if (!catalog.Units.TryGetValue(unit, out var known))
            {
                steps.Add(new ModuleStep(code, text!, null, BadUnit: true));
                continue;
            }

            steps.Add(new ModuleStep(code, text!, known.Id == dimensionless ? null : known.Id));
        }

        return steps;
    }

    /// <summary>Залежності кроків скрипта (без регістру): з контексту прив'язки, а за його браком — зі скрипта.</summary>
    private static Dictionary<string, List<string>> ScriptDependencies(CalculationBindingContext binding)
    {
        var source = binding.StepDependencies ?? binding.Script?.StepDependencies
            ?? new Dictionary<string, IReadOnlyList<string>>();
        return source.ToDictionary(p => p.Key, p => p.Value.ToList(), StringComparer.OrdinalIgnoreCase);
    }

    private static string MonthKey(int month) => "M" + month.ToString("00", CultureInfo.InvariantCulture);

    private sealed record MonthTable(
        TableInstanceRef Instance,
        string Code,
        Dictionary<int, ColumnDef> MonthColumns,
        Dictionary<string, string> CalculatedRows,
        Dictionary<int, List<(string RowKey, CellValueData Value)>> Inputs,
        HashSet<string> ZeroesTableRows);

    /// <summary>Крок модуля: код, текст виразу для трейсу й одиниця результату (спільна форма формули й кроку скрипта).</summary>
    private sealed record ModuleStep(string Code, string Expression, int? OutputUnitId, bool BadUnit = false);

    private sealed record FormulaTarget(ModuleStep Formula, MonthTable Table, string RowKey, string Namespace);

    private sealed record RowResult(List<CalculationOutputValue> Values, List<CalculationTraceStep> Steps);

    private sealed record SheetRun(
        HashSet<long> Tables,
        Dictionary<(long TableInstanceId, string RowKey), CalculationOutput> Outputs);
}
