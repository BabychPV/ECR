// src/Ecr.Application/Calculations/CalculatedCellOverlay.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// Накладає результати методологій на комірки колонок <c>Calculated</c> — у
/// зрізі сітки й в експорті (F-02, четвертий раунд UX).
/// </summary>
/// <remarks>
/// ⛔ Рішення за доками (<c>D-69</c>, <c>03-glossary.md</c> §4): результат
/// методології живе в <c>calc.CalculationResult</c> і в документ приходить
/// <b>посиланням</b> через <c>ColumnDef.DataType = Calculated</c> +
/// <c>cfg.CalculationBinding</c>, а не копією в <c>doc.CellValue</c>. Доти
/// посилання не розв'язував НІХТО: панель «Calculation results» показувала
/// R1 = 20, а колонка <c>EMISSION</c> у сітці, у xlsx і в json лишалася
/// порожньою. Тепер розв'язання — тут, одне на всі три шляхи читання, і
/// комірки з'являються в зрізі тим самим <see cref="CellRecord"/>, що й
/// введені: клієнт сітки малює колонки зі структури, а значення — зі зрізу.
///
/// ⚠ Правило зіставлення, одне на всі шляхи:
/// <list type="bullet">
/// <item>значення — числа <b>актуального</b> прогону документа й періоду
/// (<see cref="ICalculationResultStore.ReadCurrentAsync"/>);</item>
/// <item>рядок — за <c>RowKey</c> (<c>D4-26</c>: ключ переживає перестворення
/// рядка);</item>
/// <item>вихід — <c>OutputCode</c> прив'язки, версія — будь-яка версія
/// методології прив'язки (стара версія, чинна в цьому періоді, теж її);</item>
/// <item>предикат прив'язки (<c>MatchJson</c>) звужує рядки, що отримують
/// число, — тим самим <see cref="MethodologyRuleMatcher"/>, що й правила відбору
/// (F-09: доти предикат не діяв ніде);</item>
/// <item>кілька речовин одного виходу в одному рядку — сума: одиниця виходу
/// одна на всі речовини (<c>MethodologyOutput.UnitId</c>), а комірка одна.</item>
/// </list>
///
/// ⚠ Таблиця без колонки <c>Calculated</c> не коштує ЖОДНОГО запиту: зріз —
/// найгарячіше читання системи (бюджет 1.5 с), і більшість таблиць методологій
/// не мають.
///
/// ✎ project-window §10.4 (P6): період із маркером знімка (<paramref name="snapshot"/>) бере прив'язки й числа ЗНІМКА
/// (<c>arc.*</c>), а не живі <c>cfg.*</c>/<c>calc.*</c>: зміна прив'язки чи перерахунок після перенесення року не змінюють
/// архівних цифр. Період без маркера — як і досі (наживо). <c>null</c> — знімок не читається (тести).
/// </remarks>
public sealed partial class CalculatedCellOverlay(
    IMethodologyStore methodologies,
    ICalculationResultStore results,
    ILogger<CalculatedCellOverlay>? log = null,
    IArchivedCalculationSnapshot? snapshot = null)
{
    /// <summary>Скільки прикладів неоднозначних комірок потрапляє в один запис журналу.</summary>
    private const int AmbiguousSamples = 5;

    /// <summary>F200: collects where each number comes from; <c>null</c> - nobody asks.</summary>
    public ICollection<CellOrigin>? Origins { get; init; }

    /// <summary>Накладає результати на комірки кількох екземплярів таблиць одного документа й періоду.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="tables">Екземпляри з їхніми рядками, комірками й обчислюваними колонками.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Комірки кожного екземпляра — введені плюс накладені результати.</returns>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ApplyAsync(
        long documentId,
        int periodKey,
        IReadOnlyList<OverlayTable> tables,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);

        var output = tables.ToDictionary(t => t.TableInstanceId, t => t.Cells);

        var withCalculated = tables.Where(t => t.CalculatedColumnIds.Count > 0).ToList();
        if (withCalculated.Count == 0)
        {
            return output;
        }

        // ✎ P6: джерело прив'язок і чисел — знімок періоду з маркером, інакше живе (одне рішення на виклик: період один).
        var fromSnapshot = snapshot is not null
                           && await snapshot.IsSnapshotPeriodAsync(periodKey, ct).ConfigureAwait(false);
        IReadOnlyCollection<int> tableDefIds = [.. withCalculated.Select(t => t.TableDefId).Distinct()];

        // R4: an approved month keeps the bindings of its approval. A month column follows the approval of the month that OWNS it.
        IReadOnlyCollection<int> months =
            [periodKey, .. withCalculated.SelectMany(t => t.CalculatedOwnerPeriods?.Values ?? []).Distinct().Where(p => p != periodKey)];
        var read = fromSnapshot
            ? await ResultBindings.ReadArchivedAsync(methodologies, snapshot!, documentId, periodKey, months, tableDefIds, ct).ConfigureAwait(false)
            : await ResultBindings.ReadAsync(methodologies, documentId, months, tableDefIds, ct).ConfigureAwait(false);
        var bindingsOf = withCalculated.ToDictionary(t => t.TableInstanceId, t => Bindings(read, periodKey, t));
        var bindings = bindingsOf.Values.SelectMany(b => b).ToList();

        if (bindings.Count == 0)
        {
            return output;
        }

        // Q-17: вибирати з бази лише те, що може дістатися комірок цих таблиць (код виходу, версія методології,
        // екземпляр). Порт без звуження (тест-подвійник) читається повністю, як і раніше.
        IReadOnlyList<CalculationResultRow> current;
        if (fromSnapshot)
        {
            current = await snapshot!.ReadCurrentAsync(documentId, periodKey, OwnFilter(withCalculated, bindings), ct)
                .ConfigureAwait(false);
        }
        else if (results is ICurrentResultFilterReader narrow)
        {
            // ✎ LAND-YEAR L2b: колонки з чужим власником читаються з періоду-власника — у вибірку періоду перегляду не йдуть.
            var wanted = withCalculated
                .SelectMany(t => t.CalculatedColumnIds
                    .Where(c => t.CalculatedOwnerPeriods?.ContainsKey(c) != true)
                    .Select(c => (t.TableDefId, ColumnDefId: c)))
                .ToHashSet();
            var used = bindings.Where(b => wanted.Contains((b.TableDefId, b.ColumnDefId))).ToList();

            current = used.Count == 0 ? [] : await narrow
                .ReadCurrentMatchingAsync(
                    documentId,
                    periodKey,
                    new CurrentResultFilter(
                        [.. withCalculated.Select(t => t.TableInstanceId).Distinct()],
                        [.. used.Select(b => b.OutputCode).Distinct(StringComparer.OrdinalIgnoreCase)],
                        [.. used.SelectMany(b => b.VersionIds).Distinct()]),
                    ct)
                .ConfigureAwait(false);
        }
        else
        {
            current = await results.ReadCurrentAsync(documentId, periodKey, ct).ConfigureAwait(false);
        }

        // ✎ LAND-YEAR L2b: колонки з чужим власником (місячна m версії YearWithMonthColumns → період m) — числа актуальних
        // прогонів періодів-власників і їхніх екземплярів цієї таблиці.
        var owners = await OwnerResultsAsync(documentId, withCalculated, ct).ConfigureAwait(false);

        if (current.Count == 0 && owners.Results.Count == 0)
        {
            return output;
        }

        // Рядок × вихід × версія → значення; речовини одного виходу сумуються нижче.
        var byRow = current
            .Where(r => r.SourceRowKey is not null)
            .ToLookup(r => (Row: r.SourceRowKey!, Output: r.OutputCode.ToUpperInvariant()));
        var byOwnerRow = owners.Results
            .Where(r => r.SourceRowKey is not null)
            .ToLookup(r => (Period: r.PeriodKey, Row: r.SourceRowKey!, Output: r.OutputCode.ToUpperInvariant()));

        var key = new PeriodKey(periodKey);
        var ambiguous = 0;
        var samples = new List<string>(AmbiguousSamples);

        foreach (var table in withCalculated)
        {
            var tableBindings = bindingsOf[table.TableInstanceId];

            if (tableBindings.Count == 0)
            {
                continue;
            }

            var cellsByRow = table.Cells
                .GroupBy(c => c.Address.TableRowId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var overlaid = new List<CellRecord>(table.Cells.Count);
            var bound = tableBindings.Select(b => b.ColumnDefId).ToHashSet();

            // ⚠ Введене значення в колонці методології — неможливий стан
            // (`ECR-CELL-4221` відхиляє ручний запис у `Calculated`), але якщо
            // воно є, правда тут одна — число методології.
            overlaid.AddRange(table.Cells.Where(c => !bound.Contains(c.Address.ColumnDefId)));

            foreach (var (rowKey, rowId) in table.RowIdsByKey)
            {
                var rowCells = cellsByRow.GetValueOrDefault(rowId) ?? [];
                IReadOnlyDictionary<string, string?>? matchValues = null;
                var filled = new HashSet<int>();
                IReadOnlyDictionary<string, string?> rowMatchValues() => matchValues ??= rowCells.ToDictionary(
                    c => c.Address.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    c => MethodologyRuleMatcher.Text(c.Value),
                    StringComparer.Ordinal);

                // ⛔ P2-1: дві активні прив'язки на ОДНУ колонку (конфігураційна помилка
                // або законні взаємовиключні предикати) давали дві комірки з тією самою
                // адресою, і зріз падав на `ToDictionary` (500). Правило вибору, одне на
                // всі шляхи: комірку колонки дає прив'язка з НАЙБІЛЬШИМ `Id`, яка в цьому
                // рядку має число й збігається з предикатом (список прийшов за зростанням
                // `Id`, тож іде з кінця). Інші — не сумуються: сума різних виходів
                // у одній комірці була б вигаданим числом.
                foreach (var binding in Enumerable.Reverse(tableBindings))
                {
                    if (filled.Contains(binding.ColumnDefId))
                    {
                        continue;
                    }

                    // ⛔ D-401, правило відбору: A — результат ЦЬОГО екземпляра таблиці;
                    // B — без екземпляра (прогони до D-401) → тимчасове правило нижче;
                    // C — чужий екземпляр → ігноруємо. Є хоч одне A — B не береться: прогін
                    // з екземпляром точніший за застарілий.
                    // ✎ LAND-YEAR L2b: колонка з чужим власником — числа періоду-власника, «свій» екземпляр — екземпляр
                    // власника цієї таблиці; числа періоду перегляду їй не належать (інакше M09 показала б жовтень).
                    List<CalculationResultRow> candidates;
                    long? ownInstance = table.TableInstanceId;
                    if (table.CalculatedOwnerPeriods?.TryGetValue(binding.ColumnDefId, out var ownerPeriod) == true)
                    {
                        ownInstance = owners.InstanceOf(ownerPeriod, table.TableDefId);
                        candidates = [.. byOwnerRow[(ownerPeriod, rowKey, binding.OutputCode.ToUpperInvariant())]
                            .Where(r => binding.VersionIds.Contains(r.MethodologyVersionId))
                            .Select(r => new CalculationResultRow(
                                r.MethodologyVersionId, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId,
                                r.TableInstanceId))];
                    }
                    else
                    {
                        candidates = [.. byRow[(rowKey, binding.OutputCode.ToUpperInvariant())]
                            .Where(r => binding.VersionIds.Contains(r.MethodologyVersionId))];
                    }

                    var matched = CalculatedResultMatching.Resolve(binding.MatchJson, candidates, ownInstance, rowMatchValues);
                    if (matched.Kind == CalculatedMatchKind.NoValue)
                    {
                        continue;
                    }

                    filled.Add(binding.ColumnDefId);

                    // ⛔ D-401 (тимчасовий захід до `TableInstanceId` в результаті): `RowKey`
                    // унікальний лише в межах екземпляра таблиці, а результат ключується без
                    // таблиці — рядки двох таблиць з однаковим ключем потрапляли в одну
                    // комірку й сумувалися. Для ОДНІЄЇ речовини в рядку законне значення
                    // рівно одне: збіг — одне значення (не подвоєне), розбіжність — комірку
                    // не формуємо (хибне число гірше за відсутнє) і пишемо попередження.
                    // ✎ MS: правило відбору й узгодження — `CalculatedResultMatching`, спільне з рушієм скрипта.
                    if (matched.Kind == CalculatedMatchKind.Ambiguous)
                    {
                        ambiguous++;
                        if (samples.Count < AmbiguousSamples)
                        {
                            samples.Add($"{rowKey}/{binding.OutputCode}");
                        }

                        continue;
                    }

                    var total = matched.Total;
                    var unitId = matched.UnitId;
                    Origins?.Add(new CellOrigin(
                        table.TableInstanceId, rowId, binding.ColumnDefId, CalculatedResultMatching.OriginOf(binding, candidates, ownInstance)));

                    overlaid.Add(new CellRecord(
                        new CellAddress(key, rowId, binding.ColumnDefId),
                        table.TableDefId,
                        new CellValueData
                        {
                            ValueNumeric = total,
                            ValueUnitId = unitId,
                            IsCalculated = true,
                        }));
                }
            }

            output[table.TableInstanceId] = overlaid;
        }

        if (ambiguous > 0)
        {
            if (log is not null)
            {
                LogAmbiguous(log, documentId, periodKey, ambiguous, string.Join(", ", samples));
            }
        }

        return output;
    }

    /// <summary>
    /// R4: bindings of the calculated columns of one table: own columns by the viewed month, a month column by the month that owns
    /// it. The order inside a column stays: the largest id is the last.
    /// </summary>
    private static List<ColumnResultBinding> Bindings(ResultBindings read, int periodKey, OverlayTable table)
    {
        var result = new List<ColumnResultBinding>();
        foreach (var columns in table.CalculatedColumnIds.GroupBy(c =>
                     table.CalculatedOwnerPeriods is { } owners && owners.TryGetValue(c, out var owner) ? owner : periodKey))
        {
            var ids = columns.ToHashSet();
            result.AddRange(read.Of(columns.Key, table.SheetCopyId, table.TableDefId).Where(b => ids.Contains(b.ColumnDefId)));
        }

        return result;
    }

    /// <summary>
    /// ✎ P6: звуження читання знімка — те саме, що й живого (<see cref="ICurrentResultFilterReader"/>): екземпляри
    /// виклику, виходи й версії прив'язок власних (не чужих власників) колонок.
    /// </summary>
    private static CurrentResultFilter OwnFilter(
        IReadOnlyList<OverlayTable> tables, IReadOnlyList<ColumnResultBinding> bindings)
    {
        var wanted = tables
            .SelectMany(t => t.CalculatedColumnIds
                .Where(c => t.CalculatedOwnerPeriods?.ContainsKey(c) != true)
                .Select(c => (t.TableDefId, ColumnDefId: c)))
            .ToHashSet();
        var used = bindings.Where(b => wanted.Contains((b.TableDefId, b.ColumnDefId))).ToList();
        return new CurrentResultFilter(
            [.. tables.Select(t => t.TableInstanceId).Distinct()],
            [.. used.Select(b => b.OutputCode).Distinct(StringComparer.OrdinalIgnoreCase)],
            [.. used.SelectMany(b => b.VersionIds).Distinct()]);
    }

    /// <summary>
    /// ✎ LAND-YEAR L2b: числа актуальних прогонів періодів-власників колонок <c>Calculated</c> з чужим власником
    /// (<see cref="OverlayTable.CalculatedOwnerPeriods"/>) — один набір запитів на всі таблиці виклику
    /// (<see cref="ICalculationYearReader"/>: екземпляри документа за періоди-власники, далі числа лише екземплярів-власників
    /// цих таблиць і числа без екземпляра).
    /// </summary>
    /// <remarks>
    /// Немає колонок із чужим власником (усі версії, крім YearWithMonthColumns) — жодного запиту. Сховище без читача року
    /// (тест-подвійник) — порожньо: такі колонки лишаються без числа, а не з числом періоду перегляду.
    /// </remarks>
    private Task<CalculatedOwnerResults> OwnerResultsAsync(
        long documentId, IReadOnlyList<OverlayTable> tables, CancellationToken ct)
        => CalculatedOwnerResults.ReadAsync(
            results,
            documentId,
            [.. tables
                .Where(t => t.CalculatedOwnerPeriods is { Count: > 0 })
                .Select(t => (t.TableDefId, (IReadOnlyCollection<int>)[.. t.CalculatedOwnerPeriods!.Values]))],
            ct);

    /// <summary>Те саме для всього документа — шлях експорту (xlsx, csv, json).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="snapshot">Структура версії: звідси — які колонки <c>Calculated</c>.</param>
    /// <param name="instances">Екземпляри таблиць документа за період.</param>
    /// <param name="rowIds">Рядки кожного екземпляра.</param>
    /// <param name="slices">Комірки кожного екземпляра, прочитані зі сховища.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Комірки кожного екземпляра разом із накладеними результатами.</returns>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ApplyAsync(
        long documentId,
        int periodKey,
        Domain.Entities.Configuration.TemplateVersionSnapshot snapshot,
        IReadOnlyList<TableInstanceRef> instances,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> slices,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(rowIds);
        ArgumentNullException.ThrowIfNull(slices);

        var calculatedByTable = snapshot.ColumnsById.Values
            .Where(c => !c.IsDeleted && c.DataType == Domain.Enums.CellDataType.Calculated)
            .GroupBy(c => c.TableDefId)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<int>)g.Select(c => c.Id).ToHashSet());

        IReadOnlySet<int> none = new HashSet<int>();
        IReadOnlyDictionary<string, long> noRows = new Dictionary<string, long>(StringComparer.Ordinal);

        return ApplyAsync(
            documentId,
            periodKey,
            [.. instances.Select(i => new OverlayTable(
                i.TableInstanceId,
                i.TableDefId,
                rowIds.GetValueOrDefault(i.TableInstanceId) ?? noRows,
                slices.GetValueOrDefault(i.TableInstanceId) ?? [],
                calculatedByTable.GetValueOrDefault(i.TableDefId) ?? none,
                SheetCopyId: i.SheetCopyId))],
            ct);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Неоднозначні результати розрахунку не накладено (D-401): документ {DocumentId}, період {PeriodKey}, комірок {Count}, приклади (рядок/вихід): {Samples}")]
    private static partial void LogAmbiguous(ILogger logger, long documentId, int periodKey, int count, string samples);
}

/// <summary>Один екземпляр таблиці для <see cref="CalculatedCellOverlay"/>.</summary>
/// <param name="TableInstanceId">Екземпляр.</param>
/// <param name="TableDefId">Опис таблиці.</param>
/// <param name="RowIdsByKey">Рядки екземпляра: <c>RowKey</c> → <c>TableRowId</c>.</param>
/// <param name="Cells">Комірки, прочитані зі сховища.</param>
/// <param name="CalculatedColumnIds">Не видалені колонки типу <c>Calculated</c>.</param>
/// <param name="CalculatedOwnerPeriods">
/// ✎ LAND-YEAR L2b: колонки <c>Calculated</c> з ЧУЖИМ власником → період-власник (версія YearWithMonthColumns: місячна
/// колонка m → період m, <see cref="IMonthColumnRouter.ForeignColumnsAsync"/>). Число такої колонки — з актуального
/// прогону періоду-власника і його екземпляра цієї таблиці. <c>null</c>/порожньо — усі колонки свої (як до L2).
/// </param>
/// <param name="SheetCopyId">Sheet copy the instance belongs to (it is approved on its own); <c>null</c> - the original.</param>
public sealed record OverlayTable(
    long TableInstanceId,
    int TableDefId,
    IReadOnlyDictionary<string, long> RowIdsByKey,
    IReadOnlyList<CellRecord> Cells,
    IReadOnlySet<int> CalculatedColumnIds,
    IReadOnlyDictionary<int, int>? CalculatedOwnerPeriods = null,
    long? SheetCopyId = null);
