// src/Ecr.Application/Calculations/MonthRowResultOverlay.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations;

/// <summary>
/// Накладає результати модуля «місяці в колонках» на розрахункові рядки <c>F_&lt;X&gt;</c> таблиці (HSE400):
/// значення рядка за місяць показується в самій сітці документа, у колонці цього місяця.
/// </summary>
/// <remarks>
/// ⛔ <c>D-69</c>: результат методології живе в <c>calc.CalculationResult</c> і в документ приходить посиланням, а не
/// копією в <c>doc.CellValue</c>. <see cref="CalculatedCellOverlay"/> розв'язує посилання лише для колонок
/// <c>Calculated</c> і викидає всі введені комірки прив'язаної колонки — місячну колонку так прив'язати не можна:
/// у ній і ввід (рядки складу), і результат (рядки <c>F_</c>). Тут правило інше, і воно дзеркалить запис модуля:
/// <list type="bullet">
/// <item>рядок — <c>SourceRowKey</c> = ключ рядка <c>F_&lt;X&gt;</c>;</item>
/// <item>колонка — місячна колонка, чий <c>Code</c> дорівнює <c>OutputCode</c> результату;</item>
/// <item>версія — будь-яка версія методологій, прив'язаних до таблиці (<c>cfg.CalculationBinding</c>);</item>
/// <item>екземпляр — свій; результат без екземпляра береться, лише коли свого немає; чужий ігнорується (D-401);</item>
/// <item>кілька різних значень однієї комірки — комірка лишається порожньою (хибне число гірше за відсутнє).</item>
/// </list>
/// Рядки вводу не зачіпаються. Таблиця іншої розкладки або без рядків <c>F_</c> не коштує жодного запиту.
/// <para>
/// ✎ B80 N0: місячний проєкт з маршрутизованим зберіганням (Q-17, D-474) — місяць <c>m</c> рахує прогін періоду
/// <c>m</c> і пише в екземпляр періоду <c>m</c>. Тому колонка місяця з чужим власником
/// (<see cref="IMonthColumnRouter.ForeignColumnsAsync"/>) читається з екземпляра тієї самої таблиці в періоді-власнику,
/// а не з екземпляра перегляду (там може лежати застарілий результат прогону «усі місяці»). Без роутера, для річного
/// проєкту і для копій аркушів — як раніше.
/// </para>
/// <para>
/// ✎ project-window §10.4 (P6): період із маркером знімка (<paramref name="snapshot"/>) читає прив'язки й числа знімка
/// (<c>arc.*</c>) — і для свого місяця, і для кожного періоду-власника; без маркера — наживо, як і досі.
/// </para>
/// </remarks>
public sealed class MonthRowResultOverlay(
    IMethodologyStore methodologies,
    ICalculationResultStore results,
    IMonthColumnRouter? router = null,
    IArchivedCalculationSnapshot? snapshot = null)
{
    /// <summary>
    /// Чи рядок розрахунковий: ✎ no-hardcode PR11 — рядок шаблону «лише для читання» у таблиці «місяці в колонках»
    /// (<see cref="MonthColumnCalculatedRows"/>), той самий набір, що в модулі <c>month-columns</c>.
    /// </summary>
    public static bool IsCalculatedRow(TableDef table, string rowKey)
        => rowKey is not null && MonthColumnCalculatedRows.KeysOf(table).Contains(rowKey);

    /// <summary>Місячні колонки таблиці «місяці в колонках»: код колонки → її Id; порожньо — таблиця не така.</summary>
    public static IReadOnlyDictionary<string, int> MonthColumns(TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);

        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (table.LayoutKind != TableLayoutKind.MonthsInColumns)
        {
            return columns;
        }

        foreach (var column in table.Columns)
        {
            if (!column.IsDeleted && column.IsMonthColumn && column.MonthNumber is >= 1 and <= 12)
            {
                columns.TryAdd(column.Code, column.Id);
            }
        }

        return columns;
    }

    /// <summary>
    /// Накладає результати на комірки розрахункових рядків одного екземпляра таблиці; на маршрутизованому місячному документі
    /// (B80 N0) колонка місяця з чужим власником читається з екземпляра періоду-власника.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період екземпляра перегляду.</param>
    /// <param name="tableInstanceId">Екземпляр перегляду.</param>
    /// <param name="table">Опис таблиці зі знімка метаданих.</param>
    /// <param name="rowIdsByKey">Рядки екземпляра: <c>RowKey</c> → <c>TableRowId</c>.</param>
    /// <param name="cells">Комірки, прочитані зі сховища.</param>
    /// <param name="monthColumns">Місячні колонки: код → Id (<see cref="MonthColumns"/>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Sheet copy of the viewed instance; <c>null</c> - the original.</param>
    /// <returns>Ті самі комірки, де комірки розрахункових рядків у місячних колонках замінено результатами.</returns>
    public Task<IReadOnlyList<CellRecord>> ApplyAsync(
        long documentId,
        int periodKey,
        long tableInstanceId,
        TableDef table,
        IReadOnlyDictionary<string, long> rowIdsByKey,
        IReadOnlyList<CellRecord> cells,
        IReadOnlyDictionary<string, int> monthColumns,
        CancellationToken ct,
        long? sheetCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(rowIdsByKey);
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(monthColumns);
        return OfOneAsync();

        async Task<IReadOnlyList<CellRecord>> OfOneAsync()
        {
            var instance = new TableInstanceRef(tableInstanceId, documentId, table.Id, TemplateVersionId: 0, periodKey, sheetCopyId);
            return (await ApplyCoreAsync(
                    documentId, periodKey, [new ShownTable(instance, table, rowIdsByKey, cells)], _ => monthColumns, ct)
                .ConfigureAwait(false))[tableInstanceId];
        }
    }

    /// <summary>The same for several tables of one month: the commands do not grow with the tables.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Viewed month.</param>
    /// <param name="tables">Tables with the cells read from the store.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Cells by instance.</returns>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ApplyAsync(
        long documentId, int periodKey, IReadOnlyList<ShownTable> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        return ApplyCoreAsync(documentId, periodKey, tables, MonthColumns, ct);
    }

    /// <summary>A table that has calculation rows and methodologies.</summary>
    private sealed record Target(
        ShownTable Shown,
        IReadOnlyDictionary<string, int> MonthColumns,
        List<KeyValuePair<string, long>> CalculatedRows,
        IReadOnlyDictionary<int, HashSet<int>> VersionsOf,
        Dictionary<string, (int Period, long? Instance)> Owners);

    /// <summary>What one month is asked for.</summary>
    private sealed class MonthRead
    {
        public HashSet<long> Instances { get; } = [];

        public HashSet<string> Codes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<int> Versions { get; } = [];
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ApplyCoreAsync(
        long documentId,
        int periodKey,
        IReadOnlyList<ShownTable> tables,
        Func<TableDef, IReadOnlyDictionary<string, int>> monthColumnsOf,
        CancellationToken ct)
    {
        var output = tables.ToDictionary(t => t.Instance.TableInstanceId, t => t.Cells);
        var candidates = new List<(ShownTable Shown, IReadOnlyDictionary<string, int> MonthColumns, List<KeyValuePair<string, long>> Rows)>();
        foreach (var shown in tables)
        {
            var monthColumns = monthColumnsOf(shown.Table);
            if (monthColumns.Count == 0)
            {
                continue;
            }

            var calculatedKeys = MonthColumnCalculatedRows.KeysOf(shown.Table);
            var rows = shown.RowIdsByKey.Where(r => calculatedKeys.Contains(r.Key)).ToList();
            if (rows.Count > 0)
            {
                candidates.Add((shown, monthColumns, rows));
            }
        }

        if (candidates.Count == 0)
        {
            return output;
        }

        // R4: an approved month keeps the bindings of its approval, a month column those of the month that owns it. Which months
        // own a column is known only below, so all months of the year are asked for: that is the same one command.
        IReadOnlyCollection<int> months = router is { Enabled: true }
            ? [.. Enumerable.Range(1, 12).Select(m => (periodKey / 100 * 100) + m).Append(periodKey).Distinct()]
            : [periodKey];
        IReadOnlyCollection<int> tableDefIds = [.. candidates.Select(c => c.Shown.Table.Id).Distinct()];
        var bindings = await IsSnapshotAsync(periodKey, ct).ConfigureAwait(false)
            ? await ResultBindings.ReadArchivedAsync(methodologies, snapshot!, documentId, periodKey, months, tableDefIds, ct)
                .ConfigureAwait(false)
            : await ResultBindings.ReadAsync(methodologies, documentId, months, tableDefIds, ct).ConfigureAwait(false);

        var targets = new List<Target>(candidates.Count);
        foreach (var (shown, monthColumns, rows) in candidates)
        {
            var versionsOf = months.ToDictionary(
                m => m, m => bindings.Of(m, shown.Instance.SheetCopyId, shown.Table.Id).SelectMany(b => b.VersionIds).ToHashSet());
            if (versionsOf.Values.Any(v => v.Count > 0))
            {
                targets.Add(new Target(shown, monthColumns, rows, versionsOf, new(StringComparer.OrdinalIgnoreCase)));
            }
        }

        if (targets.Count == 0)
        {
            return output;
        }

        await FillOwnersAsync(documentId, periodKey, targets, ct).ConfigureAwait(false);

        // One read per month: the viewed one and each month that owns a column, for all tables together.
        var reads = new Dictionary<int, MonthRead> { [periodKey] = new() };
        foreach (var target in targets)
        {
            foreach (var code in target.MonthColumns.Keys)
            {
                var (period, instance) = OwnerOf(target, code, periodKey);
                if (instance is not { } id || !target.VersionsOf.TryGetValue(period, out var versions) || versions.Count == 0)
                {
                    continue;
                }

                if (!reads.TryGetValue(period, out var read))
                {
                    reads[period] = read = new MonthRead();
                }

                read.Instances.Add(id);
                read.Codes.Add(code);
                read.Versions.UnionWith(versions);
            }
        }

        var byPeriod = new Dictionary<int, ILookup<(string Row, string Output), CalculationResultRow>>();
        foreach (var (period, read) in reads.Where(r => r.Value.Codes.Count > 0))
        {
            var filter = new CurrentResultFilter([.. read.Instances], [.. read.Codes], [.. read.Versions]);
            var current = await IsSnapshotAsync(period, ct).ConfigureAwait(false)
                ? await snapshot!.ReadCurrentAsync(documentId, period, filter, ct).ConfigureAwait(false)
                : results is ICurrentResultFilterReader narrow
                    ? await narrow.ReadCurrentMatchingAsync(documentId, period, filter, ct).ConfigureAwait(false)
                    : await results.ReadCurrentAsync(documentId, period, ct).ConfigureAwait(false);

            byPeriod[period] = current
                .Where(r => r.SourceRowKey is not null)
                .ToLookup(r => (Row: r.SourceRowKey!.ToUpperInvariant(), Output: r.OutputCode.ToUpperInvariant()));
        }

        foreach (var target in targets)
        {
            output[target.Shown.Instance.TableInstanceId] = Overlaid(target, periodKey, byPeriod);
        }

        return output;
    }

    /// <summary>The month a column is read from and the instance of the table there; no instance - no number.</summary>
    private static (int Period, long? Instance) OwnerOf(Target target, string code, int periodKey)
        => target.Owners.TryGetValue(code, out var owner) ? owner : (periodKey, target.Shown.Instance.TableInstanceId);

    private static List<CellRecord> Overlaid(
        Target target, int periodKey, Dictionary<int, ILookup<(string Row, string Output), CalculationResultRow>> byPeriod)
    {
        var key = new PeriodKey(periodKey);
        var cells = target.Shown.Cells;
        var monthColumnIds = target.MonthColumns.Values.ToHashSet();
        var calculatedRowIds = target.CalculatedRows.Select(r => r.Value).ToHashSet();

        // ⚠ Введене в розрахунковий рядок значення — не правда: модуль його не читає, а рядок у шаблоні «лише читання».
        var overlaid = new List<CellRecord>(cells.Count + (target.CalculatedRows.Count * target.MonthColumns.Count));
        overlaid.AddRange(cells.Where(c =>
            !(calculatedRowIds.Contains(c.Address.TableRowId) && monthColumnIds.Contains(c.Address.ColumnDefId))));

        foreach (var (rowKey, rowId) in target.CalculatedRows)
        {
            foreach (var (code, columnId) in target.MonthColumns)
            {
                // Чужий місяць без екземпляра у власника — числа немає (хибне число гірше за відсутнє).
                var (period, instance) = OwnerOf(target, code, periodKey);
                if (instance is null
                    || !byPeriod.TryGetValue(period, out var byCell)
                    || !target.VersionsOf.TryGetValue(period, out var versions))
                {
                    continue;
                }

                var candidates = byCell[(rowKey.ToUpperInvariant(), code.ToUpperInvariant())]
                    .Where(r => versions.Contains(r.MethodologyVersionId)).ToList();
                var values = candidates.Where(r => r.TableInstanceId == instance).ToList();
                if (values.Count == 0)
                {
                    values = [.. candidates.Where(r => r.TableInstanceId is null)];
                }

                if (values.Count == 0)
                {
                    continue;
                }

                var first = values[0];
                if (values.Exists(v => v.Value != first.Value || v.UnitId != first.UnitId))
                {
                    continue;
                }

                overlaid.Add(new CellRecord(
                    new CellAddress(key, rowId, columnId),
                    target.Shown.Table.Id,
                    new CellValueData
                    {
                        ValueNumeric = first.Value,
                        ValueUnitId = first.UnitId,
                        IsCalculated = true,
                    }));
            }
        }

        return overlaid;
    }

    /// <summary>✎ P6: чи період читається зі знімка (є джерело знімка й маркер періоду).</summary>
    private async Task<bool> IsSnapshotAsync(int periodKey, CancellationToken ct)
        => snapshot is not null && await snapshot.IsSnapshotPeriodAsync(periodKey, ct).ConfigureAwait(false);

    /// <summary>
    /// B80 N0: колонки місяців з чужим власником → (період-власник, екземпляр тієї самої таблиці в ньому). Порожньо —
    /// роутера немає, документ/екземпляр не маршрутизований або всі місяці свої. Екземпляр <c>null</c> — у власника
    /// немає екземпляра таблиці (або сховище не вміє читати екземпляри року).
    /// </summary>
    private async Task FillOwnersAsync(long documentId, int periodKey, List<Target> targets, CancellationToken ct)
    {
        if (router is null || !router.Enabled)
        {
            return;
        }

        var routable = targets.Where(t => router.AppliesToTable(t.Shown.Table)).ToList();
        if (routable.Count == 0)
        {
            return;
        }

        // Той самий вибір, що в MonthRoutedCellStore: маршрутизований лише екземпляр, який роутер розв'язує.
        var routed = await router
            .ResolveInstancesAsync([.. routable.Select(t => t.Shown.Instance.TableInstanceId)], new PeriodKey(periodKey), ct)
            .ConfigureAwait(false);
        var foreign = new List<(Target Target, string Code, int Period)>();
        foreach (var target in routable)
        {
            if (!routed.TryGetValue(target.Shown.Instance.TableInstanceId, out var routing))
            {
                continue;
            }

            foreign.AddRange((await router
                    .ForeignColumnsAsync(routing.Document, target.Shown.Table, routing.PeriodKey, ct).ConfigureAwait(false))
                .Where(f => f.Column.IsMonthColumn
                            && target.MonthColumns.TryGetValue(f.Column.Code, out var id)
                            && id == f.Column.Id)
                .Select(f => (target, f.Column.Code, f.OwnerPeriod.Value)));
        }

        if (foreign.Count == 0)
        {
            return;
        }

        IReadOnlyList<int> periods = [.. foreign.Select(f => f.Period).Distinct().Order()];
        var instances = results is ICalculationYearReader year
            ? await year.ReadTableInstancesAsync(documentId, periods, ct).ConfigureAwait(false)
            : [];
        var originals = instances.Where(i => i.SheetCopyId is null).ToLookup(i => (i.PeriodKey, i.TableDefId));

        foreach (var (target, code, period) in foreign)
        {
            target.Owners[code] = (period, originals[(period, target.Shown.Table.Id)].FirstOrDefault()?.TableInstanceId);
        }
    }

    /// <summary>
    /// Рішення редагування зрізу, де комірки розрахункових рядків у місячних колонках — «обчислювана комірка»:
    /// сітка показує їх розрахунковими, а не просто заблокованими.
    /// </summary>
    /// <param name="decisions">Рішення зрізу (<c>CanEditSliceAsync</c>).</param>
    /// <param name="table">Опис таблиці (розрахункові рядки — її рядки «лише для читання»).</param>
    /// <param name="rowIdsByKey">Рядки екземпляра.</param>
    /// <param name="monthColumns">Місячні колонки (<see cref="MonthColumns"/>).</param>
    /// <returns>Ті самі рішення, якщо таблиця не має розрахункових рядків; інакше копія з позначками.</returns>
    /// <remarks>
    /// ⚠ Лише заміна причини показу: адрес не додає (рішення, якого не було, не з'являється), а відмову з іншої
    /// причини, ніж «рядок лише для читання», не перекриває — заборона доступу лишається забороною доступу.
    /// </remarks>
    public static IReadOnlyDictionary<CellAddress, EditDecision> MarkCalculated(
        IReadOnlyDictionary<CellAddress, EditDecision> decisions,
        TableDef table,
        IReadOnlyDictionary<string, long> rowIdsByKey,
        IReadOnlyDictionary<string, int> monthColumns)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(rowIdsByKey);
        ArgumentNullException.ThrowIfNull(monthColumns);

        if (monthColumns.Count == 0)
        {
            return decisions;
        }

        var calculatedKeys = MonthColumnCalculatedRows.KeysOf(table);
        var rowIds = rowIdsByKey.Where(r => calculatedKeys.Contains(r.Key)).Select(r => r.Value).ToHashSet();
        if (rowIds.Count == 0)
        {
            return decisions;
        }

        var columnIds = monthColumns.Values.ToHashSet();
        var marked = new Dictionary<CellAddress, EditDecision>(decisions.Count);
        foreach (var (address, decision) in decisions)
        {
            var calculated = rowIds.Contains(address.TableRowId)
                             && columnIds.Contains(address.ColumnDefId)
                             && (decision.IsAllowed || decision.Reason == EditDenyReason.RowReadOnly);
            marked[address] = calculated ? EditDecision.Deny(EditDenyReason.CalculatedCell) : decision;
        }

        return marked;
    }
}
