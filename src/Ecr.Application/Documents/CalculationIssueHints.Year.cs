// src/Ecr.Application/Documents/CalculationIssueHints.Year.cs
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>A month whose rows without a rule need a hint.</summary>
/// <param name="Period">Month.</param>
/// <param name="Issues">Its visible rows without a rule.</param>
/// <param name="CanReadColumn">Whether the reader sees a column in this month.</param>
internal sealed record CalculationIssueHintMonth(
    PeriodKey Period, IReadOnlyList<CalculationIssueRow> Issues, Func<int, bool> CanReadColumn);

/// <summary>The hints of the months of one answer: what each month would read alone is read for all of them together.</summary>
internal sealed partial class CalculationIssueHints
{
    /// <summary>The hints of <see cref="BuildAsync"/> for several months; the number of commands does not depend on how many there are.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetCopyId">Sheet copy; <c>null</c> - the original.</param>
    /// <param name="months">Months of one year.</param>
    /// <param name="shared">Period ends, table instances and published versions already read for the answer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Every asked month; <c>null</c> - the store cannot tell the bindings of several months, the caller asks month by month.</returns>
    public async Task<IReadOnlyDictionary<int, CalculationIssueHintSet>?> BuildYearAsync(
        long documentId, long? sheetCopyId, IReadOnlyList<CalculationIssueHintMonth> months, CalculationReasonsReadCache shared,
        CancellationToken ct)
    {
        var result = months.ToDictionary(m => m.Period.Value, _ => CalculationIssueHintSet.Empty);
        var open = new List<OpenMonth>();
        foreach (var month in months)
        {
            var tableIds = month.Issues.Select(i => i.TableDefId).Distinct().ToList();
            if (await shared.PeriodBoundsAsync(periods, documentId, month.Period.Value, ct).ConfigureAwait(false) is not { } bounds)
            {
                continue;
            }

            var instances = InstancesOf(
                await shared.TableInstancesOfPeriodAsync(rowStore, documentId, month.Period, ct).ConfigureAwait(false), sheetCopyId, tableIds);
            if (instances.Count > 0)
            {
                open.Add(new OpenMonth(month, bounds.PeriodEnd, tableIds, instances));
            }
        }

        if (open.Count == 0)
        {
            return result;
        }

        var bindings = await ResultBindings
            .ReadWithoutVersionsAsync(
                methodologies, documentId, [.. open.Select(o => o.Month.Period.Value)], [.. open.SelectMany(o => o.TableIds).Distinct()], ct)
            .ConfigureAwait(false);
        if (bindings is null)
        {
            return null;
        }

        var bound = open.ToDictionary(
            o => o,
            o => o.TableIds.ToDictionary(t => t, t => bindings.MethodologiesOf(o.Month.Period.Value, sheetCopyId, t)));
        var methodologyIds = bound.Values.SelectMany(b => b.Values).SelectMany(ids => ids).Distinct().Order().ToList();
        if (methodologyIds.Count == 0)
        {
            return result;
        }

        var published = (await shared.PublishedVersionsOfAsync(methodologies, methodologyIds, ct).ConfigureAwait(false))
            .ToLookup(v => v.MethodologyId);
        var chosenOf = open.ToDictionary(
            o => o, o => ChooseVersions([.. bound[o].Values.SelectMany(ids => ids).Distinct().Order()], published, o.PeriodEnd));
        var chosen = chosenOf.Values.SelectMany(v => v).Select(v => v.Id).Distinct().Order().ToList();
        if (chosen.Count == 0)
        {
            return result;
        }

        // By version, then in the order of the rules: a month takes the rules of its versions out of it in the order it would read them.
        var allRules = (await methodologies.GetRulesOfVersionsAsync(chosen, ct).ConfigureAwait(false)).Where(r => r.IsActive).ToList();
        IReadOnlyDictionary<int, MethodologyVersionLabel>? labels = null;
        var mappers = new Dictionary<int, IColumnPathMapper?>();
        async Task<IColumnPathMapper?> MapperOf(int templateVersionId)
        {
            if (!mappers.TryGetValue(templateVersionId, out var mapper))
            {
                mappers[templateVersionId] = mapper = await PrefetchedColumnMapper
                    .CreateAsync(columnMapper, templateVersionId, allRules.SelectMany(r => MethodologyRuleMatcher.ColumnIds(r.MatchJson)), ct)
                    .ConfigureAwait(false);
            }

            return mapper;
        }

        var hinted = new List<HintedMonth>();
        foreach (var month in open)
        {
            var versions = chosenOf[month];
            var ids = versions.Select(v => v.Id).ToHashSet();
            var rules = allRules.Where(r => ids.Contains(r.MethodologyVersionId)).ToList();
            var unrecognized = UnrecognizedAmong(versions, rules);
            if (rules.Count == 0 && unrecognized.Count == 0)
            {
                continue;
            }

            labels ??= await methodologies.GetVersionLabelsAsync(chosen, ct).ConfigureAwait(false);
            var (tables, columnsOf) = await TablesAsync(
                    month.Month.Issues, month.Instances, rules, unrecognized, labels, bound[month], month.Month.CanReadColumn, MapperOf, ct)
                .ConfigureAwait(false);
            if (tables.Count > 0)
            {
                hinted.Add(new HintedMonth(month, tables, columnsOf));
            }
        }

        var withColumns = hinted.Where(h => h.ColumnsOf.Count > 0).ToList();

        // An archived year has its cells in the archive, which only the slices of a month know how to read.
        var values = withColumns.Count == 0
            ? []
            : await periods.IsDocumentProjectArchivedOrArchivingAsync(documentId, ct).ConfigureAwait(false)
                ? await ValuesByMonthAsync(withColumns, ct).ConfigureAwait(false)
                : await ValuesOfYearAsync(documentId, sheetCopyId, withColumns, shared, ct).ConfigureAwait(false);
        foreach (var (month, tables, _) in hinted)
        {
            var period = month.Month.Period.Value;
            result[period] = new CalculationIssueHintSet(
                tables, values.TryGetValue(period, out var own) ? own : CalculationIssueHintSet.Empty.CurrentValues);
        }

        return result;
    }

    private async Task<Dictionary<int, IReadOnlyDictionary<(int TableDefId, string RowKey), IReadOnlyList<string>>>> ValuesByMonthAsync(
        List<HintedMonth> months, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyDictionary<(int TableDefId, string RowKey), IReadOnlyList<string>>>();
        foreach (var (month, _, columnsOf) in months)
        {
            result[month.Month.Period.Value] = await CurrentValuesAsync(month.Month.Period, month.Month.Issues, month.Instances, columnsOf, ct)
                .ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// The present values of all months: the rows by their keys in one command and the cells by their addresses in another. A column
    /// that belongs to another month takes its value from there, by the rule of the logical slice (see <see cref="LogicalOf"/>).
    /// </summary>
    private async Task<Dictionary<int, IReadOnlyDictionary<(int TableDefId, string RowKey), IReadOnlyList<string>>>> ValuesOfYearAsync(
        long documentId, long? sheetCopyId, List<HintedMonth> months, CalculationReasonsReadCache shared, CancellationToken ct)
    {
        var plans = new List<TablePlan>();
        foreach (var (month, _, columnsOf) in months)
        {
            foreach (var (tableDefId, columns) in columnsOf)
            {
                var instance = month.Instances[tableDefId];
                var foreign = await ForeignOfAsync(documentId, month.Month.Period, sheetCopyId, instance, columns, ct).ConfigureAwait(false);
                var owners = new Dictionary<int, long>();
                if (foreign.Count > 0)
                {
                    var ofYear = await shared.InstancesOfTableInYearAsync(rowStore, documentId, tableDefId, month.Month.Period.Year, ct)
                        .ConfigureAwait(false);
                    foreach (var owner in ofYear.Where(i => i.SheetCopyId is null))
                    {
                        owners.TryAdd(owner.PeriodKey, owner.TableInstanceId);
                    }
                }

                plans.Add(new TablePlan(
                    month.Month.Period, tableDefId, instance.TableInstanceId, columns, foreign, owners,
                    [.. month.Month.Issues.Where(i => i.TableDefId == tableDefId).Select(i => i.RowKey).Distinct(StringComparer.Ordinal)]));
            }
        }

        var wanted = new HashSet<RowKeyWant>();
        foreach (var plan in plans)
        {
            foreach (var key in plan.RowKeys)
            {
                wanted.Add(new RowKeyWant(plan.Period.Value, plan.TableInstanceId, key));
                foreach (var owner in plan.Foreign.Values.Select(f => f.OwnerPeriod.Value).Distinct())
                {
                    if (plan.Owners.TryGetValue(owner, out var ownerInstance))
                    {
                        wanted.Add(new RowKeyWant(owner, ownerInstance, key));
                    }
                }
            }
        }

        var rows = await rowStore
            .GetRowIdsOfKeysAsync(
                wanted.GroupBy(w => w.PeriodKey)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<long>)[.. g.Select(w => w.TableInstanceId).Distinct()]),
                wanted,
                ct)
            .ConfigureAwait(false);

        CellAddress? AddressOf(int period, long tableInstanceId, string rowKey, int columnId)
            => rows.TryGetValue(period, out var ofPeriod)
               && ofPeriod.TryGetValue(tableInstanceId, out var keys)
               && keys.TryGetValue(rowKey, out var rowId)
                ? new CellAddress(new PeriodKey(period), rowId, columnId)
                : null;

        var asked = new List<(TablePlan Plan, string RowKey, List<(ColumnDef Column, ForeignColumn? Foreign, CellAddress Own, CellAddress? Owner)> Cells)>();
        foreach (var plan in plans)
        {
            foreach (var key in plan.RowKeys)
            {
                var cells = new List<(ColumnDef Column, ForeignColumn? Foreign, CellAddress Own, CellAddress? Owner)>(plan.Columns.Count);
                foreach (var column in plan.Columns)
                {
                    if (AddressOf(plan.Period.Value, plan.TableInstanceId, key, column.Id) is not { } own)
                    {
                        break; // the row is gone: it has no present values
                    }

                    var foreign = plan.Foreign.GetValueOrDefault(column.Id);
                    var owner = foreign is not null && plan.Owners.TryGetValue(foreign.OwnerPeriod.Value, out var ownerInstance)
                        ? AddressOf(foreign.OwnerPeriod.Value, ownerInstance, key, column.Id)
                        : null;
                    cells.Add((column, foreign, own, owner));
                }

                if (cells.Count == plan.Columns.Count)
                {
                    asked.Add((plan, key, cells));
                }
            }
        }

        var addresses = asked
            .SelectMany(a => a.Cells)
            .SelectMany(c => c.Owner is { } owner ? [c.Own, owner] : new[] { c.Own })
            .Distinct()
            .ToList();
        var read = addresses.Count == 0
            ? new Dictionary<CellAddress, CellValueData>()
            : await cellStore.ReadCellsOfPeriodsAsync(addresses, ct).ConfigureAwait(false);

        var result = new Dictionary<int, IReadOnlyDictionary<(int TableDefId, string RowKey), IReadOnlyList<string>>>();
        foreach (var ofPeriod in asked.GroupBy(a => a.Plan.Period.Value))
        {
            var values = new Dictionary<(int TableDefId, string RowKey), IReadOnlyList<string>>();
            foreach (var (plan, rowKey, cells) in ofPeriod)
            {
                values[(plan.TableDefId, rowKey)] =
                [
                    .. cells.Select(c =>
                        LogicalOf(c.Column, c.Foreign, read.GetValueOrDefault(c.Own), c.Owner is { } owner ? read.GetValueOrDefault(owner) : null)
                            is { } value
                            ? MethodologyRuleMatcher.Text(value) ?? string.Empty
                            : string.Empty),
                ];
            }

            result[ofPeriod.Key] = values;
        }

        return result;
    }

    /// <summary>The asked columns that another month owns; empty - the values are those of the opened month.</summary>
    private async Task<Dictionary<int, ForeignColumn>> ForeignOfAsync(
        long documentId, PeriodKey period, long? sheetCopyId, TableInstanceRef instance, IReadOnlyList<ColumnDef> columns, CancellationToken ct)
    {
        // The values of a sheet copy are its own in every month.
        if (monthRouter is not { Enabled: true } || sheetCopyId is not null)
        {
            return [];
        }

        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId);
        if (table is null || !monthRouter.AppliesToTable(table)
            || await monthRouter.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return [];
        }

        var ids = columns.Select(c => c.Id).ToHashSet();
        return (await monthRouter
                .ForeignColumnsAsync(document with { TemplateVersionId = instance.TemplateVersionId }, table, period, ct)
                .ConfigureAwait(false))
            .Where(f => f.OwnerPeriod != period && ids.Contains(f.Column.Id))
            .ToDictionary(f => f.Column.Id);
    }

    /// <summary>
    /// The value a person sees in the opened month. A calculated column of another month: only what stands there. An entered one: the
    /// calculated value of the opened month when it holds one, otherwise what was entered in the owner month.
    /// </summary>
    private static CellValueData? LogicalOf(ColumnDef column, ForeignColumn? foreign, CellValueData? own, CellValueData? owner)
    {
        if (foreign is null)
        {
            return own;
        }

        if (foreign.OwnerComputes)
        {
            return owner;
        }

        var calculated = own is { IsCalculated: true } ? own : null;
        return calculated is not null && Holds(calculated, column.DataType)
            ? calculated
            : owner is { IsCalculated: false } ? owner : calculated;
    }

    /// <summary>Whether a cell holds a value of the type of its column.</summary>
    private static bool Holds(CellValueData value, CellDataType type) => type switch
    {
        CellDataType.String => value.ValueString is not null,
        CellDataType.Bool => value.ValueBool is not null,
        CellDataType.Date => value.ValueDate is not null,
        CellDataType.Lookup => value.ValueRegistryEntryId is not null,
        CellDataType.Unit => value.ValueUnitId is not null,
        _ => value.ValueNumeric is not null,
    };

    /// <summary>A month that has a period and table instances.</summary>
    private sealed record OpenMonth(
        CalculationIssueHintMonth Month, DateOnly PeriodEnd, List<int> TableIds, Dictionary<int, TableInstanceRef> Instances);

    /// <summary>A month with at least one hint.</summary>
    private sealed record HintedMonth(
        OpenMonth Month, List<CalculationIssueTableHintDto> Tables, Dictionary<int, IReadOnlyList<ColumnDef>> ColumnsOf);

    /// <summary>What to read for one table of one month.</summary>
    private sealed record TablePlan(
        PeriodKey Period, int TableDefId, long TableInstanceId, IReadOnlyList<ColumnDef> Columns, Dictionary<int, ForeignColumn> Foreign,
        Dictionary<int, long> Owners, IReadOnlyList<string> RowKeys);
}
