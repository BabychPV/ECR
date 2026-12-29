// src/Ecr.Application/Validation/PermitCoverageIssues.cs
using Ecr.Application.Localization;
using Ecr.Application.Permits.Validity;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Validation;

/// <summary>
/// Rule (h4), human 08.11: EXISTING violations of «permit validity covers the months with data» are listed in Issues
/// («Validate») with the reason and the fix — rows whose permit misses a month with data, and a header permit that misses
/// a month the document holds data in.
/// </summary>
/// <remarks>
/// <para>
/// Same rule as the write path (<see cref="PermitMonthCoverage"/>, <see cref="PermitTargets"/>), read on the LOGICAL slice
/// (<c>ICellStore.ReadSlicesAsync</c>: with Q-17 routing the month cells come from their owner instances).
/// </para>
/// <para>
/// Severity <c>Error</c>: the data contradicts the permit and must be fixed. Months go to the parameters as <c>01.2026</c>
/// — the text is assembled in the READER's language on reading (<see cref="ValidationMessageTemplates.Localize"/>).
/// </para>
/// <para>
/// ⚠ Cost: nothing unless the document has a permit-type column or header field (in-memory test,
/// <see cref="IPermitRegistryIndex"/>); then one batched slice read of the permit tables only, and one entries query.
/// </para>
/// </remarks>
public static class PermitCoverageIssues
{
    /// <summary>Rule code of a row finding.</summary>
    public const string RowRuleCode = "PERMIT-VALIDITY";

    /// <summary>Rule code of feature (j) j3: a month shared by two permits of the row holds one value (blocks Submit).</summary>
    public const string SplitRuleCode = "PERMIT-SPLIT";

    /// <summary>Rule code of F200: the parts of a calculated number no longer give it (Warning).</summary>
    public const string PartsRuleCode = "PERMIT-PARTS";

    /// <summary>Runs the check over the period's original instances and the header.</summary>
    /// <param name="permitTargets">Permit-type Lookup targets; <c>null</c> — the rule is off.</param>
    /// <param name="registries">Registry entries.</param>
    /// <param name="cells">Cell store (logical slices).</param>
    /// <param name="rows">Row store.</param>
    /// <param name="periods">Period bounds.</param>
    /// <param name="headers">Header values.</param>
    /// <param name="dataMonths">Document months with data (header permit); <c>null</c> — header not checked.</param>
    /// <param name="snapshot">Template version of the document.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="instances">Original table instances of the period.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="language">Language of the fallback text.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="history">Feature (j): permit history of rows; <c>null</c> — rows have no history.</param>
    /// <param name="columnMapper">
    /// ✎ B2 (L5, дефект 3): Id сегментів історії рядків (чинна версія) → колонки версії <paramref name="snapshot"/>;
    /// <c>null</c> — Id як є (тести).
    /// </param>
    /// <param name="shownResults">F200: the numbers of methodologies, read only where parts of them are stored; <c>null</c> — tests.</param>
    /// <param name="monthRouter">
    /// F334: in a year document a month answers for its own numbers only, and the other months of the calendar for theirs;
    /// <c>null</c> (tests, a copy of a sheet) — every number the month shows is checked.
    /// </param>
    public static async Task<IReadOnlyList<ValidationMessage>> RunAsync(
        IPermitRegistryIndex? permitTargets,
        IRegistryStore registries,
        ICellStore cells,
        IRowStore rows,
        IPeriodStore periods,
        IDocumentHeaderStore headers,
        IPermitDataMonthsReader? dataMonths,
        TemplateVersionSnapshot snapshot,
        long documentId,
        IReadOnlyList<TableInstanceRef> instances,
        PeriodKey periodKey,
        string language,
        CancellationToken ct,
        IPermitHistoryStore? history = null,
        IColumnPathMapper? columnMapper = null,
        Calculations.ShownResults? shownResults = null,
        IMonthColumnRouter? monthRouter = null)
    {
        ArgumentNullException.ThrowIfNull(registries);
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(periods);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(instances);

        var tables = snapshot.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);
        var anyLookup = tables.Values.Any(t => t.Columns.Any(c => !c.IsDeleted && c.DataType == CellDataType.Lookup))
                        || snapshot.HeaderFields.Any(f => !f.IsDeleted && f.LookupRegistryDefId is not null);
        if (permitTargets is null || !anyLookup)
        {
            return [];
        }

        var isPermitTarget = await PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);

        var permitColumnsOf = tables.Values
            .Select(t => (Table: t, Columns: t.Columns
                .Where(c => !c.IsDeleted && c.DataType == CellDataType.Lookup && c.LookupRegistryDefId is { } target && isPermitTarget(target))
                .ToList()))
            .Where(x => x.Columns.Count > 0)
            .ToDictionary(x => x.Table.Id, x => x.Columns);

        var otherMonths = await UnitLimitScope.OtherMonthsAsync(monthRouter, snapshot, documentId, periodKey, ct).ConfigureAwait(false);
        var messages = new List<ValidationMessage>();
        messages.AddRange(await RowFindingsAsync(
                registries, cells, rows, periods, snapshot, tables, permitColumnsOf, documentId, instances, periodKey, language, history,
                columnMapper, shownResults, otherMonths, ct)
            .ConfigureAwait(false));

        if (dataMonths is not null)
        {
            messages.AddRange(await HeaderFindingsAsync(
                    registries, headers, dataMonths, snapshot, isPermitTarget, [.. permitColumnsOf.Keys], documentId, language, otherMonths, ct)
                .ConfigureAwait(false));
        }

        if (history is not null)
        {
            messages.AddRange(await HeaderSplitFindingsAsync(
                    history, registries, cells, rows, headers, periods, snapshot, tables, permitColumnsOf, documentId, instances, periodKey,
                    language, shownResults, otherMonths, ct)
                .ConfigureAwait(false));
        }

        return messages;
    }

    private static async Task<List<ValidationMessage>> RowFindingsAsync(
        IRegistryStore registries,
        ICellStore cells,
        IRowStore rows,
        IPeriodStore periods,
        TemplateVersionSnapshot snapshot,
        Dictionary<int, TableDef> tables,
        Dictionary<int, List<ColumnDef>> permitColumnsOf,
        long documentId,
        IReadOnlyList<TableInstanceRef> instances,
        PeriodKey periodKey,
        string language,
        IPermitHistoryStore? history,
        IColumnPathMapper? columnMapper,
        Calculations.ShownResults? shownResults,
        IReadOnlySet<DateOnly> otherMonths,
        CancellationToken ct)
    {
        var permitInstances = instances.Where(i => permitColumnsOf.ContainsKey(i.TableDefId)).ToList();
        if (permitInstances.Count == 0)
        {
            return [];
        }

        var ids = permitInstances.ConvertAll(i => i.TableInstanceId);
        var slices = await cells.ReadSlicesAsync(ids, periodKey, ct).ConfigureAwait(false);
        var rowIdsByInstance = await rows.GetRowIdsBatchAsync(ids, periodKey, ct).ConfigureAwait(false);
        (rowIdsByInstance, slices) = await Security.LateRows
            .LeaveOutAsync(rows, Security.LateRowsOf.Month, periodKey, rowIdsByInstance, slices, ct).ConfigureAwait(false);

        // Rows with a permit: instance → row → its cells.
        var byRow = new List<(TableInstanceRef Instance, long RowId, Dictionary<int, CellValueData> Cells)>();
        foreach (var instance in permitInstances)
        {
            if (!slices.TryGetValue(instance.TableInstanceId, out var slice))
            {
                continue;
            }

            var permitIds = permitColumnsOf[instance.TableDefId].Select(c => c.Id).ToHashSet();
            foreach (var row in slice.GroupBy(c => c.Address.TableRowId))
            {
                var rowCells = row.ToDictionary(c => c.Address.ColumnDefId, c => c.Value);
                if (rowCells.Any(p => permitIds.Contains(p.Key) && p.Value.ValueRegistryEntryId is not null))
                {
                    byRow.Add((instance, row.Key, rowCells));
                }
            }
        }

        if (byRow.Count == 0)
        {
            return [];
        }

        // ✎ Feature (j) P2: rows with a permit history (logical key: table, sheet copy, row key, permit column).
        // ✎ B2 (L5, дефект 3): сегменти після переносу «з місяця» лежать на Id ЧИННОЇ версії для всіх періодів, а таблиця й
        // колонка рядка — версії періоду (`snapshot`): ключ групи — Id, перекладені у версію періоду (як у читанні історії).
        // Без переносу (усі колонки сегментів у версії періоду) — без жодного звернення.
        var rowSegments = history is null
            ? []
            : (await history.ListAsync(documentId, ct).ConfigureAwait(false))
                .Select(r => r.Segment)
                .Where(s => s.TableDefId is not null)
                .ToList();
        var translate = rowSegments.Count == 0
            ? Permits.History.SegmentTranslation.Identity
            : await Permits.History.SegmentTranslation.ForRowsAsync(rowSegments, snapshot, columnMapper, ct).ConfigureAwait(false);
        var segmentsOf = rowSegments
            .Where(s => translate.Table(s) is not null && translate.Column(s) is not null)
            .GroupBy(s => (translate.Table(s)!.Value, s.SheetCopyId, s.RowKey!, translate.Column(s)!.Value))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Domain.Entities.Documents.PermitSegment>)[.. g.OrderBy(s => s.ValidFrom)]);

        var entryIds = byRow
            .SelectMany(r => r.Cells.Values.Select(v => v.ValueRegistryEntryId))
            .OfType<long>()
            .Concat(segmentsOf.Values.SelectMany(s => s.Select(x => x.RegistryEntryId)))
            .Distinct()
            .ToList();
        var entries = (await registries.FindEntriesByIdsAsync(entryIds, ct).ConfigureAwait(false)).ToDictionary(e => e.Id);
        if (segmentsOf.Count == 0 && !entries.Values.Any(e => e.ValidFrom is not null || e.ValidTo is not null))
        {
            return [];
        }

        var parts = segmentsOf.Count == 0
            ? []
            : await history!.PartsAsync(
                    documentId,
                    [.. segmentsOf.Values
                        .SelectMany(s => s.Where(x => x.ValidFrom.Day > 1).Select(x => (x.ValidFrom.Year * 100) + x.ValidFrom.Month))
                        .Append(periodKey.Value)   // ✎ C-10: ключ частин колонки без місяця в квартальному/річному проєкті — сам PeriodKey.
                        .Distinct()],
                    ct)
                .ConfigureAwait(false);

        var bounds = await periods.FindPeriodBoundsAsync(documentId, periodKey.Value, ct).ConfigureAwait(false);
        var results = await ResultsOfPartsAsync(
            shownResults, documentId, periodKey, parts, permitInstances, tables, rowIdsByInstance, slices, ct).ConfigureAwait(false);
        var yearNumbers = segmentsOf.Count == 0
            ? null
            : await Permits.History.YearNumbers.ReadAsync(periods, snapshot, documentId, periodKey, bounds, ct).ConfigureAwait(false);
        var messages = new List<ValidationMessage>();
        var withParts = RowsWithParts(parts);
        var keyOf = rowIdsByInstance.ToDictionary(i => i.Key, i => i.Value.ToDictionary(p => p.Value, p => p.Key));

        foreach (var (instance, rowId, rowCells) in byRow)
        {
            var table = tables[instance.TableDefId];
            var monthOf = PermitMonthCoverage.MonthColumns(table).ToDictionary(c => c.Id, c => (int)c.MonthNumber!.Value);
            var permitColumns = permitColumnsOf[table.Id];
            var permitIds = permitColumns.Select(c => c.Id).ToHashSet();
            var periodMonths = bounds is { } b ? PermitMonthCoverage.MonthsOfPeriod(b.PeriodStart, b.PeriodEnd) : [];
            var rowKey = keyOf.GetValueOrDefault(instance.TableInstanceId)?.GetValueOrDefault(rowId);

            // F334: a row of another month is checked in that month, whichever month shows it.
            if (monthOf.Count == 0 && rowKey is not null && otherMonths.Count > 0
                && RowMonths.Has(table) && RowMonths.Of(snapshot, table.Id, rowKey) is { } monthOfRow
                && otherMonths.Contains(PermitMonthCoverage.Month(periodKey.Year, monthOfRow)))
            {
                continue;
            }

            List<DateOnly> months =
            [
                .. PermitMonthCoverage.RowMonthsWithData(monthOf, periodKey.Year, rowCells, permitIds, periodMonths)
                    .Where(m => !otherMonths.Contains(m)),
            ];
            List<DateOnly> calculatedOnly =
            [
                .. PermitMonthCoverage.RowCalculatedOnlyMonths(monthOf, periodKey.Year, rowCells, permitIds, periodMonths)
                    .Where(m => !otherMonths.Contains(m)),
            ];

            // F200: the number of a methodology is no cell, so a row may hold parts of it and nothing else.
            if (months.Count == 0 && calculatedOnly.Count == 0
                && (rowKey is null || !withParts.Contains((table.Id, instance.SheetCopyId, rowKey))))
            {
                continue;
            }

            foreach (var column in permitColumns)
            {
                if (rowCells.GetValueOrDefault(column.Id)?.ValueRegistryEntryId is not { } entryId
                    || !entries.TryGetValue(entryId, out var entry))
                {
                    continue;
                }

                if (rowKey is not null
                    && segmentsOf.TryGetValue((table.Id, instance.SheetCopyId, rowKey, column.Id), out var segments))
                {
                    messages.AddRange(HistoryFindings(
                        table, instance, rowKey, column, entryId, segments, entries, parts, rowCells, months, calculatedOnly,
                        periodKey, bounds, yearNumbers?.AreOfAnotherMonth(table, instance.SheetCopyId, rowKey) == true, language,
                        c => results?.Find(instance.TableInstanceId, rowId, c), results is not null, otherMonths));
                    continue;
                }

                var uncovered = PermitMonthCoverage.Uncovered(entry.ValidFrom, entry.ValidTo, months);
                if (uncovered.Count > 0)
                {
                    messages.Add(RowMessage(table.Id, rowKey, column, entry, uncovered, language));
                }

                // Human 08.11 («Попередження», F13-p210): months with ONLY calculated values outside the permit — a Warning
                // at the permit cell; Save, the header and Submit are never blocked by them.
                var calculatedUncovered = PermitMonthCoverage.Uncovered(entry.ValidFrom, entry.ValidTo, calculatedOnly);
                if (calculatedUncovered.Count > 0)
                {
                    messages.Add(CalculatedMessage(table.Id, rowKey, column, entry, calculatedUncovered, language));
                }

                // Human 08.11: a permit starting/ending mid-month still covers the month (never blocked) — the partial
                // days are named in a non-blocking Warning at the month cell (or the permit cell without month columns).
                foreach (var month in months.Except(uncovered))
                {
                    if (PermitMonthCoverage.PartialDays(entry.ValidFrom, entry.ValidTo, month) is not { } days)
                    {
                        continue;
                    }

                    var monthColumn = table.Columns.FirstOrDefault(c => monthOf.TryGetValue(c.Id, out var m) && m == month.Month);
                    messages.Add(PartialMessage(table.Id, rowKey, column, monthColumn ?? column, entry, month, days, language));
                }
            }
        }

        return messages;
    }

    /// <summary>
    /// Feature (j) P2: findings of a row WITH permit history. Months with data — against every permit in force in them, each
    /// on its own days (Error, as without history); calculated-only months — against the permit in force on the month's last
    /// day (never split, coordinator 09.11; Warning); a shared month holding one value — <c>PERMIT-SPLIT</c> Error at the cell
    /// (blocks Submit, j3). No partial-month warning: the split itself names the days.
    /// </summary>
    private static List<ValidationMessage> HistoryFindings(
        TableDef table,
        TableInstanceRef instance,
        string rowKey,
        ColumnDef column,
        long baseEntryId,
        IReadOnlyList<Domain.Entities.Documents.PermitSegment> segments,
        Dictionary<long, RegistryEntry> entries,
        IReadOnlyList<Domain.Entities.Documents.CellPermitPart> parts,
        IReadOnlyDictionary<int, CellValueData> rowCells,
        IReadOnlyList<DateOnly> months,
        IReadOnlyList<DateOnly> calculatedOnly,
        PeriodKey periodKey,
        PeriodBounds? bounds,
        bool ofAnotherMonth,
        string language,
        Func<int, (CellValueData Value, Calculations.ResultOrigin Origin)?> resultOf,
        bool resultsRead,
        IReadOnlySet<DateOnly> otherMonths)
    {
        var messages = new List<ValidationMessage>();
        var spans = Permits.History.PermitHistoryCoverage.SpansOf(baseEntryId, segments);

        var uncovered = Permits.History.PermitHistoryCoverage.Uncovered(spans, entries, months);
        if (uncovered.Count > 0
            && Permits.History.PermitHistoryCoverage.FirstUncoveredEntry(spans, entries, uncovered[0]) is { } guiltyId
            && entries.TryGetValue(guiltyId, out var guilty))
        {
            messages.Add(RowMessage(table.Id, rowKey, column, guilty, uncovered, language));
        }

        foreach (var group in calculatedOnly
                     .Select(m => (Month: m, Entry: Permits.History.PermitHistoryCoverage.OnLastDay(spans, m).EntryId))
                     .GroupBy(x => x.Entry))
        {
            if (entries.TryGetValue(group.Key, out var credited)
                && PermitMonthCoverage.Uncovered(credited.ValidFrom, credited.ValidTo, group.Select(x => x.Month)) is { Count: > 0 } missed)
            {
                messages.Add(CalculatedMessage(table.Id, rowKey, column, credited, missed, language));
            }
        }

        foreach (var unit in ofAnotherMonth ? [] : Permits.History.PermitHistoryReader.SplitUnits(table, periodKey, bounds, spans))
        {
            if (otherMonths.Contains(unit.First))
            {
                continue;
            }

            var inMonth = Permits.History.PermitTimeline.InUnit(spans, unit);
            var monthKey = unit.PartKey;
            var permits = string.Join(" / ", inMonth.Select(s => entries.TryGetValue(s.EntryId, out var e)
                ? (e.DisplayL10n.Get("en") is { Length: > 0 } shown ? shown : e.Code.ToString())
                : "…"));
            AddOutOfDateParts(
                messages, table, periodKey, unit, rowCells,
                [.. parts.Where(p => p.PeriodKeyValue == monthKey && p.TableDefId == table.Id && p.SheetCopyId == instance.SheetCopyId
                                     && string.Equals(p.RowKey, rowKey, StringComparison.Ordinal))],
                inMonth.Count, NameOf(entries, inMonth[^1].EntryId), rowKey, language, resultOf, resultsRead);
            foreach (var cell in Permits.History.PermitHistoryReader.DataCellsInUnit(
                         table, periodKey, rowCells, new HashSet<int> { column.Id }, unit))
            {
                var cellParts = parts
                    .Where(p => p.PeriodKeyValue == monthKey && p.TableDefId == table.Id && p.SheetCopyId == instance.SheetCopyId
                                && string.Equals(p.RowKey, rowKey, StringComparison.Ordinal) && p.ColumnDefId == cell.Id)
                    .ToList();
                if (HasItsParts(cell, rowCells, cellParts, inMonth.Count))
                {
                    continue;
                }

                messages.Add(SplitMessage(
                    table.Id, rowKey, cell, unit.Label, permits, rowCells.GetValueOrDefault(cell.Id)?.ValueNumeric, cellParts, inMonth.Count, language));
            }
        }

        return messages;
    }

    /// <summary>
    /// Ship 2 (jh2): rows of tables WITHOUT their own permit column rely on the header permit; when the header permit
    /// changed mid-month, each of their cells with entered data in that month must be split — <c>PERMIT-SPLIT</c> Error at
    /// the cell (blocks Submit), as for a row's own permit change.
    /// </summary>
    private static async Task<List<ValidationMessage>> HeaderSplitFindingsAsync(
        IPermitHistoryStore history,
        IRegistryStore registries,
        ICellStore cells,
        IRowStore rows,
        IDocumentHeaderStore headers,
        IPeriodStore periods,
        TemplateVersionSnapshot snapshot,
        Dictionary<int, TableDef> tables,
        Dictionary<int, List<ColumnDef>> permitColumnsOf,
        long documentId,
        IReadOnlyList<TableInstanceRef> instances,
        PeriodKey periodKey,
        string language,
        Calculations.ShownResults? shownResults,
        IReadOnlySet<DateOnly> otherMonths,
        CancellationToken ct)
    {
        var relying = instances.Where(i => !permitColumnsOf.ContainsKey(i.TableDefId) && tables.ContainsKey(i.TableDefId)).ToList();
        if (relying.Count == 0)
        {
            return [];
        }

        var segments = (await history.ListAsync(documentId, ct).ConfigureAwait(false))
            .Select(r => r.Segment)
            .Where(s => s.HeaderFieldDefId is not null)
            .GroupBy(s => s.HeaderFieldDefId!.Value)
            .OrderBy(g => g.Key)
            .FirstOrDefault();
        if (segments is null)
        {
            return [];
        }

        var values = await headers.GetValuesAsync(documentId, ct).ConfigureAwait(false);
        if (!values.TryGetValue(segments.Key, out var headerValue) || headerValue.ValueRegistryEntryId is not { } baseId)
        {
            return [];
        }

        var spans = Permits.History.PermitHistoryCoverage.SpansOf(baseId, segments);
        var shared = Permits.History.PermitTimeline.SharedMonths(spans);

        // ✎ C-10: межі потрібні лише коли є таблиця без місячних колонок (одиниця = період комірки).
        var bounds = relying.Any(i => PermitMonthCoverage.MonthColumns(tables[i.TableDefId]).Count == 0)
            ? await periods.FindPeriodBoundsAsync(documentId, periodKey.Value, ct).ConfigureAwait(false)
            : null;
        if (shared.Count == 0
            && (bounds is null || !Permits.History.PermitTimeline.IsShared(spans, Permits.History.PermitSplitUnit.OfPeriod(periodKey, bounds))))
        {
            return [];
        }

        var entries = (await registries.FindEntriesByIdsAsync([.. spans.Select(s => s.EntryId).Distinct()], ct).ConfigureAwait(false))
            .ToDictionary(e => e.Id);
        var parts = await history
            .PartsAsync(documentId, [.. shared.Select(m => (m.Year * 100) + m.Month).Append(periodKey.Value).Distinct()], ct)
            .ConfigureAwait(false);
        var ids = relying.ConvertAll(i => i.TableInstanceId);
        var slices = await cells.ReadSlicesAsync(ids, periodKey, ct).ConfigureAwait(false);
        var keys = await rows.GetRowIdsBatchAsync(ids, periodKey, ct).ConfigureAwait(false);
        (keys, slices) = await Security.LateRows
            .LeaveOutAsync(rows, Security.LateRowsOf.Month, periodKey, keys, slices, ct).ConfigureAwait(false);
        var results = await ResultsOfPartsAsync(shownResults, documentId, periodKey, parts, relying, tables, keys, slices, ct).ConfigureAwait(false);
        var yearNumbers = await Permits.History.YearNumbers.ReadAsync(periods, snapshot, documentId, periodKey, bounds, ct).ConfigureAwait(false);
        var messages = new List<ValidationMessage>();
        var withParts = RowsWithParts(parts);

        foreach (var instance in relying)
        {
            var table = tables[instance.TableDefId];
            var keyOf = keys.TryGetValue(instance.TableInstanceId, out var map) ? map.ToDictionary(p => p.Value, p => p.Key) : [];
            var rowsOf = (slices.GetValueOrDefault(instance.TableInstanceId) ?? [])
                .GroupBy(c => c.Address.TableRowId)
                .ToDictionary(g => g.Key, g => g.ToDictionary(c => c.Address.ColumnDefId, c => c.Value));
            foreach (var (id, key) in keyOf)
            {
                // F200: the number of a methodology is no cell, so a row with parts of it may have no stored cell at all.
                if (withParts.Contains((table.Id, instance.SheetCopyId, key)))
                {
                    rowsOf.TryAdd(id, []);
                }
            }

            foreach (var (rowId, byColumn) in rowsOf)
            {
                if (keyOf.GetValueOrDefault(rowId) is not { } rowKey
                    || yearNumbers.AreOfAnotherMonth(table, instance.SheetCopyId, rowKey))
                {
                    continue;
                }

                foreach (var unit in Permits.History.PermitHistoryReader.SplitUnits(table, periodKey, bounds, spans)
                             .Where(u => !otherMonths.Contains(u.First)))
                {
                    var inMonth = Permits.History.PermitTimeline.InUnit(spans, unit);
                    var monthKey = unit.PartKey;
                    var permits = string.Join(" / ", inMonth.Select(s => entries.TryGetValue(s.EntryId, out var e)
                        ? (e.DisplayL10n.Get("en") is { Length: > 0 } shown ? shown : e.Code.ToString())
                        : "…"));
                    AddOutOfDateParts(
                        messages, table, periodKey, unit, byColumn,
                        [.. parts.Where(p => p.PeriodKeyValue == monthKey && p.TableDefId == table.Id && p.SheetCopyId == instance.SheetCopyId
                                             && string.Equals(p.RowKey, rowKey, StringComparison.Ordinal))],
                        inMonth.Count, NameOf(entries, inMonth[^1].EntryId), rowKey, language,
                        c => results?.Find(instance.TableInstanceId, rowId, c), results is not null);
                    foreach (var cell in Permits.History.PermitHistoryReader.DataCellsInUnit(
                                 table, periodKey, byColumn, new HashSet<int>(), unit))
                    {
                        var cellParts = parts
                            .Where(p => p.PeriodKeyValue == monthKey && p.TableDefId == table.Id && p.SheetCopyId == instance.SheetCopyId
                                        && string.Equals(p.RowKey, rowKey, StringComparison.Ordinal) && p.ColumnDefId == cell.Id)
                            .ToList();
                        if (HasItsParts(cell, byColumn, cellParts, inMonth.Count))
                        {
                            continue;
                        }

                        messages.Add(SplitMessage(
                            table.Id, rowKey, cell, unit.Label, permits, byColumn.GetValueOrDefault(cell.Id)?.ValueNumeric, cellParts, inMonth.Count, language));
                    }
                }
            }
        }

        return messages;
    }

    /// <summary>The rows that have stored parts of a number of a methodology.</summary>
    private static HashSet<(int TableDefId, long? SheetCopyId, string RowKey)> RowsWithParts(IReadOnlyList<Domain.Entities.Documents.CellPermitPart> parts)
        => [.. parts.Where(p => p.MethodologyId is not null).Select(p => (p.TableDefId, p.SheetCopyId, p.RowKey))];

    /// <summary>
    /// F200: parts of a calculated number that no longer give it - a Warning at the cell, never a stop: the report counts the number whole to the
    /// permit of the last day until it is divided again.
    /// </summary>
    private static void AddOutOfDateParts(
        List<ValidationMessage> messages, TableDef table, PeriodKey periodKey, Permits.History.PermitSplitUnit unit,
        IReadOnlyDictionary<int, CellValueData> rowCells, List<Domain.Entities.Documents.CellPermitPart> rowParts, int partCount, string lastPermit,
        string rowKey, string language, Func<int, (CellValueData Value, Calculations.ResultOrigin Origin)?> resultOf, bool resultsRead)
    {
        if (rowParts.Count == 0)
        {
            return;
        }

        // F04: a number that a person put in place of the formula's one is asked to be divided, as an error; the same cell is not named twice.
        var entered = Permits.History.PermitHistoryReader
            .DataCellsInUnit(table, periodKey, rowCells, new HashSet<int>(), unit).Select(c => c.Id).ToHashSet();
        foreach (var cell in Permits.History.PermitHistoryReader.NumericColumnsInUnit(table, periodKey, unit))
        {
            var parts = rowParts.Where(p => p.ColumnDefId == cell.Id && p.ValueNumeric is not null).ToList();
            var isResult = cell.DataType == CellDataType.Calculated;
            var result = isResult ? resultOf(cell.Id) : null;
            var number = isResult ? result?.Value : rowCells.GetValueOrDefault(cell.Id);
            if (parts.Count == 0
                || entered.Contains(cell.Id)
                || (isResult && !resultsRead)
                || !Permits.History.PermitHistoryReader.IsCalculated(cell, rowCells)
                || (Permits.History.PermitHistoryReader.IsDivided(parts, partCount, number)
                    && Permits.History.PermitHistoryReader.AreOf(parts, cell, result?.Origin)))
            {
                continue;
            }

            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["month"] = unit.Label,
                ["column"] = MessageNames.Text(cell.HeaderL10n, language, cell.Code),
                ["entered"] = Permits.History.PermitHistoryReader.Shown(parts.Sum(p => p.ValueNumeric)),
                ["calculated"] = Permits.History.PermitHistoryReader.Shown(number?.ValueNumeric),
                ["permit"] = lastPermit,
            };
            messages.Add(new ValidationMessage(
                ValidationSeverity.Warning,
                PartsRuleCode,
                ValidationMessageTemplates.Render(ValidationMessageTemplates.PermitPartsOutOfDate, language, parameters),
                table.Id,
                rowKey,
                cell.Code,
                BlocksSave: false,
                MessageKey: ValidationMessageTemplates.PermitPartsOutOfDate,
                Params: parameters));
        }
    }

    /// <summary>The number of a shared month has to be divided: it has no parts yet, or all its parts are there and give another number.</summary>
    private static ValidationMessage SplitMessage(
        int tableDefId, string rowKey, ColumnDef cell, string month, string permits, decimal? number,
        List<Domain.Entities.Documents.CellPermitPart> cellParts, int partCount, string language)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["month"] = month,
            ["column"] = MessageNames.Text(cell.HeaderL10n, language, cell.Code),
            ["permits"] = permits,
        };
        var key = ValidationMessageTemplates.PermitSplitNeeded;
        if (Permits.History.PermitHistoryReader.IsSplit(cellParts, partCount))
        {
            var entered = cellParts.Where(p => p.PartNo <= partCount).Sum(p => p.ValueNumeric ?? 0m);
            key = ValidationMessageTemplates.PermitSplitDiffers;
            parameters["number"] = Permits.History.PermitHistoryReader.Shown(number);
            parameters["entered"] = Permits.History.PermitHistoryReader.Shown(entered);
            parameters["difference"] = Permits.History.PermitHistoryReader.Shown(number - entered);
        }

        return new ValidationMessage(
            ValidationSeverity.Error,
            SplitRuleCode,
            ValidationMessageTemplates.Render(key, language, parameters),
            tableDefId,
            rowKey,
            cell.Code,
            BlocksSave: false,
            MessageKey: key,
            Params: parameters);
    }

    /// <summary>
    /// F200: the numbers of methodologies that have stored parts, to tell whether the parts still give them; <c>null</c> - there are no such parts,
    /// and nothing is read.
    /// </summary>
    private static async Task<Calculations.ResultNumbers?> ResultsOfPartsAsync(
        Calculations.ShownResults? shownResults, long documentId, PeriodKey periodKey, IReadOnlyList<Domain.Entities.Documents.CellPermitPart> parts,
        IReadOnlyList<TableInstanceRef> instances, Dictionary<int, TableDef> tables,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds, IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> slices,
        CancellationToken ct)
    {
        var ofResults = parts.Where(p => p.MethodologyId is not null).ToList();
        if (shownResults is null || ofResults.Count == 0)
        {
            return null;
        }

        var asked = new List<Calculations.ShownTable>();
        foreach (var instance in instances)
        {
            var keys = ofResults.Where(p => p.TableDefId == instance.TableDefId && p.SheetCopyId == instance.SheetCopyId)
                .Select(p => p.RowKey).ToHashSet(StringComparer.Ordinal);
            var ids = (rowIds.GetValueOrDefault(instance.TableInstanceId) ?? new Dictionary<string, long>())
                .Where(r => keys.Contains(r.Key)).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
            if (ids.Count > 0)
            {
                var wanted = ids.Values.ToHashSet();
                asked.Add(new Calculations.ShownTable(
                    instance, tables[instance.TableDefId], ids,
                    [.. (slices.GetValueOrDefault(instance.TableInstanceId) ?? []).Where(c => wanted.Contains(c.Address.TableRowId))]));
            }
        }

        var columns = ofResults.Select(p => p.ColumnDefId).ToHashSet();
        return await shownResults.NumbersAsync(documentId, periodKey.Value, asked, _ => columns, ct).ConfigureAwait(false);
    }

    /// <summary>The rule of the history page: the parts of a formula's number, also of a manual one in its place, must give it.</summary>
    private static bool HasItsParts(
        ColumnDef cell, IReadOnlyDictionary<int, CellValueData> rowCells, List<Domain.Entities.Documents.CellPermitPart> cellParts, int partCount)
        => Permits.History.PermitHistoryReader.IsCalculated(cell, rowCells)
            ? Permits.History.PermitHistoryReader.IsDivided(cellParts, partCount, rowCells.GetValueOrDefault(cell.Id))
            : Permits.History.PermitHistoryReader.IsSplit(cellParts, partCount);

    private static string NameOf(Dictionary<long, RegistryEntry> entries, long entryId)
        => !entries.TryGetValue(entryId, out var entry) ? "…"
            : entry.DisplayL10n.Get("en") is { Length: > 0 } shown ? shown : entry.Code.ToString();

    private static ValidationMessage PartialMessage(
        int tableDefId, string? rowKey, ColumnDef permitColumn, ColumnDef at, RegistryEntry entry, DateOnly month,
        (DateOnly First, DateOnly Last) days, string language)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["permit"] = entry.DisplayL10n.Get("en") is { Length: > 0 } shown ? shown : entry.Code,
            ["column"] = permitColumn.Code,
            ["month"] = month.ToString("MM.yyyy", System.Globalization.CultureInfo.InvariantCulture),
            ["days"] = PermitMonthCoverage.DescribeDays(days),
        };
        MessageNames.Store(parameters, "column", permitColumn.HeaderL10n);

        return new ValidationMessage(
            ValidationSeverity.Warning,
            RowRuleCode,
            ValidationMessageTemplates.Render(ValidationMessageTemplates.PermitPartialMonth, language, parameters),
            tableDefId,
            rowKey,
            at.Code,
            BlocksSave: false,
            MessageKey: ValidationMessageTemplates.PermitPartialMonth,
            Params: parameters);
    }

    private static async Task<List<ValidationMessage>> HeaderFindingsAsync(
        IRegistryStore registries,
        IDocumentHeaderStore headers,
        IPermitDataMonthsReader dataMonths,
        TemplateVersionSnapshot snapshot,
        Func<int, bool> isPermitTarget,
        IReadOnlyCollection<int> ownPermitTables,
        long documentId,
        string language,
        IReadOnlySet<DateOnly> otherMonths,
        CancellationToken ct)
    {
        var fields = snapshot.HeaderFields
            .Where(f => !f.IsDeleted && f.LookupRegistryDefId is { } target && isPermitTarget(target))
            .ToList();
        if (fields.Count == 0)
        {
            return [];
        }

        // ✎ B2 L2: значення — у Id полів версії ПЕРІОДУ (`fields` — з її знімка), а не чинної версії документа.
        var values = await headers.GetValuesForVersionAsync(documentId, snapshot.TemplateVersionId, ct).ConfigureAwait(false);
        var picked = fields
            .Where(f => values.TryGetValue(f.Id, out var v) && v.ValueRegistryEntryId is not null)
            .Select(f => (Field: f, EntryId: values[f.Id].ValueRegistryEntryId!.Value))
            .ToList();
        if (picked.Count == 0)
        {
            return [];
        }

        var entries = (await registries.FindEntriesByIdsAsync([.. picked.Select(p => p.EntryId).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(e => e.Id);
        var windowed = picked
            .Where(p => entries.TryGetValue(p.EntryId, out var e) && (e.ValidFrom is not null || e.ValidTo is not null))
            .ToList();
        if (windowed.Count == 0)
        {
            return [];
        }

        var byKind = await dataMonths.DocumentMonthsByKindAsync(documentId, ownPermitTables, ct).ConfigureAwait(false);
        var messages = new List<ValidationMessage>();

        foreach (var (field, entryId) in windowed.OrderBy(p => p.Field.Code, StringComparer.Ordinal))
        {
            var entry = entries[entryId];

            // Human 08.11 («Попередження»): months of the covered tables with ONLY calculated values outside the permit — a
            // Warning at the header field; the header save (ECR-HDR-4223) and Submit are never blocked by them.
            var calculatedUncovered = PermitMonthCoverage.Uncovered(entry.ValidFrom, entry.ValidTo, byKind.CalculatedOnly.Where(m => !otherMonths.Contains(m)));
            if (calculatedUncovered.Count > 0)
            {
                messages.Add(HeaderCalculatedMessage(field, entry, calculatedUncovered, language));
            }

            var uncovered = PermitMonthCoverage.Uncovered(entry.ValidFrom, entry.ValidTo, byKind.WithData.Where(m => !otherMonths.Contains(m)));
            if (uncovered.Count == 0)
            {
                continue;
            }

            var parameters = MessageNames.Store(Parameters(entry, uncovered, field.Code), "column", field.LabelL10n);
            messages.Add(new ValidationMessage(
                ValidationSeverity.Error,
                ErrorCodes.HeaderValueInvalid,
                ValidationMessageTemplates.Render(ValidationMessageTemplates.PermitHeaderMonthsNotCovered, language, parameters),
                TableDefId: 0,
                RowKey: null,
                ColumnCode: null,
                BlocksSave: false,
                MessageKey: ValidationMessageTemplates.PermitHeaderMonthsNotCovered,
                Params: parameters));
        }

        return messages;
    }

    private static ValidationMessage RowMessage(
        int tableDefId, string? rowKey, ColumnDef column, RegistryEntry entry, IReadOnlyList<DateOnly> uncovered, string language)
    {
        var parameters = Parameters(entry, uncovered, MessageNames.Text(column.HeaderL10n, language, column.Code));
        return new ValidationMessage(
            ValidationSeverity.Error,
            RowRuleCode,
            ValidationMessageTemplates.Render(ValidationMessageTemplates.PermitMonthsNotCovered, language, parameters),
            tableDefId,
            rowKey,
            column.Code,
            BlocksSave: false,
            MessageKey: ValidationMessageTemplates.PermitMonthsNotCovered,
            Params: parameters);
    }

    private static ValidationMessage CalculatedMessage(
        int tableDefId, string? rowKey, ColumnDef column, RegistryEntry entry, IReadOnlyList<DateOnly> uncovered, string language)
    {
        var parameters = Parameters(entry, uncovered, MessageNames.Text(column.HeaderL10n, language, column.Code));
        var key = uncovered.Count == 1
            ? ValidationMessageTemplates.PermitCalculatedNotCoveringOne
            : ValidationMessageTemplates.PermitCalculatedNotCovering;
        return new ValidationMessage(
            ValidationSeverity.Warning,
            RowRuleCode,
            ValidationMessageTemplates.Render(key, language, parameters),
            tableDefId,
            rowKey,
            column.Code,
            BlocksSave: false,
            MessageKey: key,
            Params: parameters);
    }

    private static ValidationMessage HeaderCalculatedMessage(
        HeaderFieldDef field, RegistryEntry entry, IReadOnlyList<DateOnly> uncovered, string language)
    {
        var parameters = MessageNames.Store(Parameters(entry, uncovered, field.Code), "column", field.LabelL10n);
        var key = uncovered.Count == 1
            ? ValidationMessageTemplates.PermitHeaderCalculatedNotCoveringOne
            : ValidationMessageTemplates.PermitHeaderCalculatedNotCovering;
        return new ValidationMessage(
            ValidationSeverity.Warning,
            ErrorCodes.HeaderValueInvalid,
            ValidationMessageTemplates.Render(key, language, parameters),
            TableDefId: 0,
            RowKey: null,
            ColumnCode: null,
            BlocksSave: false,
            MessageKey: key,
            Params: parameters);
    }

    private static Dictionary<string, string> Parameters(RegistryEntry entry, IReadOnlyList<DateOnly> uncovered, string column)
        => new(StringComparer.Ordinal)
        {
            // ⚠ Permit number in the default language: the parameters are stored and shown to readers of any language.
            ["permit"] = entry.DisplayL10n.Get("en") is { Length: > 0 } shown ? shown : entry.Code,
            ["validity"] = PermitMonthCoverage.DescribeValidity(entry.ValidFrom, entry.ValidTo),
            ["months"] = PermitMonthCoverage.DescribeMonthsNumeric(uncovered),
            ["column"] = column,
        };
}
