// src/Ecr.Application/Validation/RelationCheckRunner.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Validation;

/// <summary>
/// Знахідки зв'язків виду Check (D-230) для панелі валідації документа (<c>ValidateDocumentHandler</c>).
/// </summary>
/// <remarks>
/// Той самий раннер кличе й <c>SubmitSheetHandler</c> (зв'язки, де бодай одна сторона — таблиця його аркуша): Check із
/// <c>Block</c> (→ <c>Error</c>) блокує подання, <c>Warn</c> потребує підтвердження.
/// Вартість: один запит <c>ListTableRelationsAsync</c> на версію шаблону; версія без активних Check —
/// більше нічого не читається. Схеми — ПРИПУЩЕННЯ (<c>RelationSpec.cs</c>); зв'язок із хибною схемою
/// (її відхиляє PUT, але могла бути збережена раніше) мовчки пропускається, а не валить перевірку.
/// </remarks>
public static class RelationCheckRunner
{
    /// <summary>Runs the checks over the instances of a month.</summary>
    /// <param name="store">Relations of the versions.</param>
    /// <param name="cellStore">Cells.</param>
    /// <param name="rowStore">Rows.</param>
    /// <param name="metadata">Versions.</param>
    /// <param name="instances">Tables of the document in the month.</param>
    /// <param name="periodKey">Checked month.</param>
    /// <param name="language">Language of the fallback text.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="defaults">Defaults of columns; <c>null</c> - none.</param>
    /// <param name="monthRouter">
    /// F334: a year document leaves a comparison of numbers of another month to that month; <c>null</c> (tests, a copy of a sheet) - all are checked.
    /// </param>
    /// <param name="ofTables">Only comparisons of which one side is one of these tables (the submitted sheet); <c>null</c> - all.</param>
    /// <param name="results">F335: results of methodologies as the grid shows them, read only if a comparison names one; <c>null</c> - tests.</param>
    public static async Task<IReadOnlyList<ValidationMessage>> RunAsync(
        ITemplateVersionStore store,
        ICellStore cellStore,
        IRowStore rowStore,
        IMetadataCache metadata,
        IReadOnlyList<TableInstanceRef> instances,
        PeriodKey periodKey,
        string language,
        CancellationToken ct,
        ColumnDefaultValues? defaults = null,
        IMonthColumnRouter? monthRouter = null,
        ShownResults? results = null,
        IReadOnlyCollection<int>? ofTables = null)
    {
        var messages = new List<ValidationMessage>();

        foreach (var versionId in instances.Select(i => i.TemplateVersionId).Distinct())
        {
            var checks = new List<(TableRelationDef Relation, RelationMatchSpec Match, CheckSpec Spec)>();
            foreach (var relation in await store.ListTableRelationsAsync(versionId, ct).ConfigureAwait(false))
            {
                if (!relation.IsActive || relation.RelationKind != TableRelationKind.Check
                    || (ofTables is not null && !ofTables.Contains(relation.SourceTableDefId) && !ofTables.Contains(relation.TargetTableDefId)))
                {
                    continue;
                }

                var match = RelationSpecParser.ParseMatch(relation.MatchJson);
                var spec = RelationSpecParser.ParseCheck(relation.MapJson);
                if (match.IsOk && spec.IsOk)
                {
                    checks.Add((relation, match.Value!, spec.Value!));
                }
            }

            if (checks.Count == 0)
            {
                continue;
            }

            var tableIds = checks.SelectMany(c => new[] { c.Relation.SourceTableDefId, c.Relation.TargetTableDefId }).ToHashSet();
            var wanted = instances.Where(i => i.TemplateVersionId == versionId && tableIds.Contains(i.TableDefId)).ToList();
            var ids = wanted.Select(i => i.TableInstanceId).ToList();
            var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);

            var cells = await cellStore.ReadSlicesAsync(ids, periodKey, ct).ConfigureAwait(false);
            var rowIds = await rowStore.GetRowIdsBatchAsync(ids, periodKey, ct).ConfigureAwait(false);
            (rowIds, cells) = await Security.LateRows
                .LeaveOutAsync(rowStore, Security.LateRowsOf.Month, periodKey, rowIds, cells, ct).ConfigureAwait(false);

            if (results is not null && TablesWithResults(snapshot, checks) is { Count: > 0 } withResults)
            {
                var shown = await results.ApplyAsync(
                    instances[0].DocumentId, periodKey.Value,
                    [.. wanted.Where(i => withResults.ContainsKey(i.TableDefId))
                        .Select(i => ResultsInRules.Shown(i, withResults[i.TableDefId], rowIds, cells))],
                    ct).ConfigureAwait(false);
                var all = new Dictionary<long, IReadOnlyList<CellRecord>>(cells);
                foreach (var (instanceId, ofInstance) in shown)
                {
                    all[instanceId] = ofInstance;
                }

                cells = all;
            }

            // ✎ C-5 (рішення PO 11.11, 02b §6.3): Check порівнює значення з дефолтом незаповнених комірок, як формули.
            var defaultSet = defaults is null
                ? ColumnDefaultSet.Empty
                : await defaults.ForVersionAsync(versionId, ct).ConfigureAwait(false);

            var rowsByTable = new Dictionary<int, List<RelationRow>>();
            foreach (var instance in wanted)
            {
                var instanceRowIds = rowIds.TryGetValue(instance.TableInstanceId, out var instanceRows)
                    ? instanceRows
                    : new Dictionary<string, long>(StringComparer.Ordinal);
                var rows = BuildRows(
                    snapshot,
                    defaultSet.Complete(
                        cells.TryGetValue(instance.TableInstanceId, out var instanceCells) ? instanceCells : [],
                        instance.TableDefId, instanceRowIds, periodKey),
                    instanceRowIds);

                if (!rowsByTable.TryGetValue(instance.TableDefId, out var list))
                {
                    rowsByTable[instance.TableDefId] = list = [];
                }

                list.AddRange(rows);
            }

            foreach (var (relation, match, spec) in checks.OrderBy(c => c.Relation.Code, StringComparer.Ordinal))
            {
                if (!rowsByTable.TryGetValue(relation.SourceTableDefId, out var source)
                    || !rowsByTable.TryGetValue(relation.TargetTableDefId, out var target))
                {
                    continue;
                }

                if (CheckEvaluator.NoKeysNotice(relation.Code, relation.TargetTableDefId, match, source, target, language) is { } notice)
                {
                    messages.Add(notice);
                }

                var failures = CheckEvaluator.Failures(match, spec, source, target);
                if (failures.Count > 0)
                {
                    failures = await OfMonthAsync(monthRouter, snapshot, relation, spec, failures, instances[0].DocumentId, periodKey, ct)
                        .ConfigureAwait(false);
                }

                messages.AddRange(CheckEvaluator.ToMessages(relation.Code, relation.TargetTableDefId, spec, failures, language, relation.SourceTableDefId));
            }
        }

        return messages;
    }

    /// <summary>F335: the tables where a comparison reads a column that a methodology fills, as a number or as a key.</summary>
    private static Dictionary<int, TableDef> TablesWithResults(
        TemplateVersionSnapshot snapshot, List<(TableRelationDef Relation, RelationMatchSpec Match, CheckSpec Spec)> checks)
    {
        var tables = snapshot.Sheets.SelectMany(s => s.Tables).DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var found = new Dictionary<int, TableDef>();
        foreach (var (relation, match, spec) in checks)
        {
            Add(relation.SourceTableDefId, match.Keys.Select(k => k.Source).Append(spec.Left));
            Add(relation.TargetTableDefId, match.Keys.Select(k => k.Target).Append(spec.Right));
        }

        return found;

        void Add(int tableDefId, IEnumerable<string> codes)
        {
            if (tables.TryGetValue(tableDefId, out var table)
                && codes.Any(code => table.Columns.Any(c => c.Code == code && MethodologyResultReads.IsResult(table, c))))
            {
                found[tableDefId] = table;
            }
        }
    }

    /// <summary>F334: the differences the checked month answers for; one where both numbers are of another month, or one is and the other has no month, is not.</summary>
    private static async Task<IReadOnlyList<CheckRowResult>> OfMonthAsync(
        IMonthColumnRouter? router, TemplateVersionSnapshot snapshot, TableRelationDef relation, CheckSpec spec,
        IReadOnlyList<CheckRowResult> failures, long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        var tables = snapshot.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted).ToList();
        if (tables.Find(t => t.Id == relation.SourceTableDefId) is not { } source
            || tables.Find(t => t.Id == relation.TargetTableDefId) is not { } target
            || source.Columns.FirstOrDefault(c => !c.IsDeleted && c.Code == spec.Left) is not { } left
            || target.Columns.FirstOrDefault(c => !c.IsDeleted && c.Code == spec.Right) is not { } right)
        {
            return failures;
        }

        var ofSource = await UnitLimitScope.ForAsync(router, documentId, periodKey, source, ct).ConfigureAwait(false);
        var ofTarget = await UnitLimitScope.ForAsync(router, documentId, periodKey, target, ct).ConfigureAwait(false);
        return ofSource.IsEverything && ofTarget.IsEverything
            ? failures
            : [.. failures.Where(f => !UnitLimitScope.LeaveToAnotherMonth(
                snapshot, (ofSource, left, f.SourceRowKey), (ofTarget, right, f.TargetRowKey)))];
    }

    private static string? DateKey(DateTime? value)
        => value is not { } d
            ? null
            : d.TimeOfDay == TimeSpan.Zero
                ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : d.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    /// <summary>Комірки зрізу → рядки зі значеннями за кодами колонок.</summary>
    public static IReadOnlyList<RelationRow> BuildRows(
        TemplateVersionSnapshot snapshot, IReadOnlyList<CellRecord> cells, IReadOnlyDictionary<string, long> rowIds)
    {
        var keyById = rowIds.ToDictionary(kv => kv.Value, kv => kv.Key);
        var numbers = rowIds.Keys.ToDictionary(k => k, _ => new Dictionary<string, decimal?>(), StringComparer.Ordinal);
        var texts = rowIds.Keys.ToDictionary(k => k, _ => new Dictionary<string, string?>(), StringComparer.Ordinal);

        foreach (var cell in cells)
        {
            if (cell.Value.IsEmpty
                || !keyById.TryGetValue(cell.Address.TableRowId, out var rowKey)
                || !snapshot.ColumnsById.TryGetValue(cell.Address.ColumnDefId, out var column))
            {
                continue;
            }

            numbers[rowKey][column.Code] = cell.Value.ValueNumeric;
            // ⚠ Date/Bool теж ключі (аудит L7-07): без них рядок джерела мовчки випадав зі зіставлення.
            texts[rowKey][column.Code] = cell.Value.ValueString
                ?? cell.Value.ValueRegistryEntryId?.ToString(CultureInfo.InvariantCulture)
                ?? cell.Value.ValueUnitId?.ToString(CultureInfo.InvariantCulture)
                ?? DateKey(cell.Value.ValueDate)
                ?? (cell.Value.ValueBool is { } flag ? (flag ? "TRUE" : "FALSE") : null);
        }

        return [.. rowIds.Keys.Order(StringComparer.Ordinal).Select(k => new RelationRow(k, numbers[k], texts[k]))];
    }
}
