using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// Submitted and approved months that would show another value after the move although the version changes nothing on their sheet
/// (owner, 22.12: an approved month never changes by itself), and the columns with these values.
/// </summary>
/// <remarks>
/// In a year template a non-month value belongs to the first month and every month shows it. So a month changes when the first month
/// has another value than the month's own copy, and when the recalculation after the move writes the shared column anew. That is
/// about originals only: a copy of a sheet keeps and shows the values of each month itself, also in a year template. Another binding
/// and a hidden column reach a copy like an original.
/// </remarks>
internal sealed class LockedMonthChanges
{
    private readonly HashSet<LockedMonth> _months = [];
    private readonly Dictionary<string, HashSet<LockedMonth>> _columns = new(StringComparer.Ordinal);

    /// <summary>The months, with the sheet of the SOURCE version, as the states of the sheets are kept until the move ends.</summary>
    public IReadOnlySet<LockedMonth> Months => _months;

    /// <summary>Column of the target version (<c>SHEET.TABLE.COLUMN</c>) → how many of the months show it.</summary>
    public IEnumerable<(string Path, int Months)> Columns
        => _columns.Select(c => (c.Key, c.Value.Count)).OrderBy(c => c.Key, StringComparer.Ordinal);

    private readonly Dictionary<(string Path, string Kind), (long Rows, SortedSet<int> Months)> _notices = [];

    /// <summary>Kind of a report item: empty rows an approved month would get; the number is the rows.</summary>
    internal const string RowsAppearKind = "LockedMonthRowsAppear";

    /// <summary>Kind of a report item: empty rows an approved month would no longer show; the number is the rows.</summary>
    internal const string RowsDisappearKind = "LockedMonthRowsDisappear";

    /// <summary>Kind of a report item: a total of the year that is calculated in another way: by another formula, or from
    /// months that are; approved months show the new number.</summary>
    internal const string YearTotalKind = "YearTotalFormula";

    /// <summary>
    /// Kind of a report item: a new column the approved months don't have, with these months. They show it empty until they are returned
    /// to work; nothing in them changes.
    /// </summary>
    internal const string ColumnAfterApprovalKind = "ColumnAfterApproval";

    /// <summary>What changes in the months without a refusal: empty rows, new columns the months don't have, and totals of the year calculated by another formula.</summary>
    public IEnumerable<VersionMigrationItem> Notices => NoticesOf(null);

    /// <summary><see cref="Notices"/> with the periods named by their kind.</summary>
    /// <param name="kind">Kind of the periods of the project; <c>null</c> - months.</param>
    public IEnumerable<VersionMigrationItem> NoticesOf(PeriodKind? kind)
        => _notices.OrderBy(n => n.Key.Path, StringComparer.Ordinal).ThenBy(n => n.Key.Kind, StringComparer.Ordinal)
            .Select(n => new VersionMigrationItem(
                n.Key.Path, n.Key.Kind, ChangeClass.Presentation, n.Value.Rows,
                NewValue: Permits.Validity.PermitMonthCoverage.DescribePeriods(n.Value.Months, kind)));

    /// <summary>Finds them.</summary>
    /// <param name="states">Submitted and approved sheets, on the source version.</param>
    /// <param name="plan">The plan: its sheets and the shared columns with a new or changed formula.</param>
    /// <param name="graph">The columns of the target version.</param>
    /// <param name="values">Differences the store found (only for a move from "a copy per month" to "a year").</param>
    /// <param name="yearTarget">The target version keeps the year in one copy.</param>
    /// <param name="bindingColumns">Columns the target version binds to other results (<see cref="VersionMigrationBindings"/>).</param>
    /// <param name="hidden">
    /// Months in which a column the target version hides holds a number, or a column it adds would show a result at once.
    /// </param>
    /// <param name="yearSource">The source version keeps the year in one copy.</param>
    /// <param name="periodKeys">The calendar of the project.</param>
    public static LockedMonthChanges Find(
        IReadOnlyList<VersionMigrationLockedSheet> states, VersionMigrationPlan plan, SharedColumnGraph graph,
        IReadOnlyList<VersionMigrationLockedChange> values, bool yearTarget, IReadOnlyCollection<int> bindingColumns,
        IReadOnlyList<VersionMigrationHiddenValue> hidden, bool yearSource, IReadOnlyList<int> periodKeys)
    {
        var result = new LockedMonthChanges();
        var all = states
            .Where(s => plan.Sheets.ContainsKey(s.SheetDefId))
            .Select(s => new Locked(
                new LockedMonth(s.DocumentId, s.SheetDefId, s.SheetCopyId, s.PeriodKey), plan.Sheets[s.SheetDefId],
                string.Equals(s.Status, nameof(DocumentStatus.Approved), StringComparison.Ordinal), s.HoldsBindings))
            .ToList();
        var firstOfYear = periodKeys.GroupBy(p => p / 100).ToDictionary(g => g.Key, g => g.Min());
        var late = plan.LateColumns.Select(c => c.ColumnDefId).ToHashSet();

        // A person can't see the number any more (owner, 23.12). In a year template a shared one stands in the first month and every
        // month of the original shows it.
        var approvedMonths = all.Where(l => l.IsApproved).ToLookup(l => (l.Month.DocumentId, l.Month.SheetCopyId, l.TargetSheetDefId));
        foreach (var value in hidden)
        {
            if (graph.Find(value.ColumnDefId) is not { } column)
            {
                continue;
            }

            var shared = yearSource && !column.IsMonth && value.SheetCopyId is null;
            var year = value.PeriodKey / 100;
            if (shared && value.PeriodKey != firstOfYear.GetValueOrDefault(year))
            {
                continue;   // nobody sees the copy of a later month
            }

            result.Add(graph, value.ColumnDefId, approvedMonths[(value.DocumentId, value.SheetCopyId, column.SheetDefId)]
                .Where(l => (shared ? l.PeriodKey / 100 == year : l.PeriodKey == value.PeriodKey)
                            // The bindings an approval holds don't have the new column, so the month doesn't show its number.
                            && !(late.Contains(value.ColumnDefId) && l.HoldsBindings)));
        }

        // The number comes from the binding of the version at once, in every layout, also in the first month and in a copy. Only for an
        // approval from before the update: a later one holds its bindings (R4), and a submitted month is calculated again by the move.
        var bySheet = all.Where(l => l.IsApproved && !l.HoldsBindings).ToLookup(l => l.TargetSheetDefId);
        foreach (var column in bindingColumns.Where(c => !plan.UnseenColumnIds.Contains(c)))
        {
            result.Add(graph, column, bySheet[graph.Find(column)?.SheetDefId ?? 0]);
        }

        foreach (var column in plan.LateColumns)
        {
            foreach (var month in all.Where(l => l.IsApproved && l.TargetSheetDefId == column.SheetDefId))
            {
                result.Notice(column.Path, ColumnAfterApprovalKind, 0, month.PeriodKey);
            }
        }

        if (!yearTarget)
        {
            return result;
        }

        var locked = all.Where(l => l.Month.SheetCopyId is null).ToList();
        var changesOf = values.ToLookup(v => (v.DocumentId, Year: v.PeriodKey / 100));
        foreach (var year in locked.GroupBy(l => (l.Month.DocumentId, Year: l.PeriodKey / 100)))
        {
            var first = firstOfYear.GetValueOrDefault(year.Key.Year);
            foreach (var change in changesOf[year.Key])
            {
                // An approved month shows a total anew with every open month, a different one is no change of the month.
                if (change.Kind == LockedChangeKind.Calculated && graph.IsTotal(change.ColumnDefId))
                {
                    continue;
                }

                if (change.Kind is LockedChangeKind.EmptyRowShown or LockedChangeKind.EmptyRowNotShown)
                {
                    if (graph.FindTable(change.TableDefId) is { } table
                        && year.Any(l => l.PeriodKey == change.PeriodKey && l.TargetSheetDefId == table.SheetDefId))
                    {
                        result.Notice(
                            table.Path, change.Kind == LockedChangeKind.EmptyRowShown ? RowsAppearKind : RowsDisappearKind, change.Rows, change.PeriodKey);
                    }

                    continue;
                }

                var sheet = graph.Find(change.ColumnDefId)?.SheetDefId;
                var readers = change.Kind is LockedChangeKind.RowNotShown or LockedChangeKind.RowShown ? new HashSet<int>() : graph.ReaderSheets(change.ColumnDefId);
                result.Add(graph, change.ColumnDefId, year.Where(l =>
                    l.PeriodKey == change.PeriodKey
                    && ((l.TargetSheetDefId == sheet && change.Kind != LockedChangeKind.CopiedIntoFirstMonth && !plan.UnseenColumnIds.Contains(change.ColumnDefId))
                        || (l.IsApproved && readers.Contains(l.TargetSheetDefId)))));
            }

            // The recalculation after the move writes the first month, and by the same rule: a formula of a table kept once for the year
            // while any month is open, everything else while the first month is not approved. A submitted month is recalculated anyway,
            // with a mark (B79), so only the approved ones count.
            var writes = year.GroupBy(l => l.TargetSheetDefId).ToDictionary(sheet => sheet.Key, sheet =>
            {
                var states = sheet.ToDictionary(l => l.PeriodKey, l => l.IsApproved ? DocumentStatus.Approved : DocumentStatus.Submitted);
                return (
                    FirstMonth: SheetWriteRule.Writes(states.GetValueOrDefault(first), sheet.Key, writeSubmitted: true, writeApproved: false, approverEditSheets: null),
                    Year: SheetWriteRule.WritesYear(
                        periodKeys.Where(p => p / 100 == year.Key.Year).Select(p => states.GetValueOrDefault(p)), sheet.Key, writeSubmitted: true,
                        writeApproved: false, approverEditSheets: null));
            });
            bool IsWritten(int column)
                => graph.Find(column) is { } c
                   && (!writes.TryGetValue(c.SheetDefId, out var written) || (graph.IsWrittenByYear(column) ? written.Year : written.FirstMonth));

            // A static table and a result of a methodology follow the first month alone. A column whose formulas write only rows of months is left
            // out: there the calculation goes by the month of the row, and an approved one keeps its rows.
            bool IsRefused(int column)
                => graph.IsWrittenByYear(column)
                    ? SheetWriteRule.RefusesNewFormula(graph.KindOf(column), IsWritten(column))
                    : !graph.IsTotal(column) && IsWritten(column);
            var changed = plan.SharedFormulaColumnIds.Where(c => !graph.WritesOnlyRowsOfMonths(c)).ToList();
            var formulas = changed.Where(IsRefused).ToList();
            var copied = changesOf[year.Key].Where(c => c.Kind == LockedChangeKind.CopiedIntoFirstMonth).Select(c => c.ColumnDefId).Distinct().ToList();
            var rewritten = graph.Downstream(formulas.Concat(copied), IsWritten).Where(c => !graph.WritesOnlyRowsOfMonths(c)).Concat(formulas).ToHashSet();

            // Owner, 22.12: a total of the year may change. The person reads it before the move, not after it: also a total that gets another
            // number only because the open months are calculated with a changed shared one.
            foreach (var total in graph.TotalsReached(changed.Concat(copied), IsWritten).Concat(changed.Where(graph.IsTotal)).Distinct()
                         .Where(c => IsWritten(c) && !plan.UnseenColumnIds.Contains(c) && !late.Contains(c)))
            {
                var column = graph.Find(total)!;
                foreach (var month in year.Where(l => l.IsApproved && l.TargetSheetDefId == column.SheetDefId))
                {
                    result.Notice(column.Path, YearTotalKind, 0, month.PeriodKey);
                }
            }

            if (rewritten.Count == 0)
            {
                continue;
            }

            // The first month too: it is approved here only when the year is written over it.
            var approved = year.Where(l => l.IsApproved).ToLookup(l => l.TargetSheetDefId);
            // No approved month has a new column (ColumnAfterApprovalKind). What reads it does show another number: it stays in the walk.
            foreach (var column in rewritten.Where(c => !plan.UnseenColumnIds.Contains(c) && !late.Contains(c)))
            {
                result.Add(graph, column, approved[graph.Find(column)!.SheetDefId]);
            }
        }

        return result;
    }

    private void Notice(string path, string kind, int rows, int periodKey)
    {
        var (before, months) = _notices.GetValueOrDefault((path, kind), (0, []));
        months.Add(periodKey);
        _notices[(path, kind)] = (before + rows, months);
    }

    private void Add(SharedColumnGraph graph, int columnDefId, IEnumerable<Locked> months)
    {
        foreach (var month in months)
        {
            _months.Add(month.Month);
            if (graph.Find(columnDefId) is { } column)
            {
                if (!_columns.TryGetValue(column.Path, out var shown))
                {
                    _columns[column.Path] = shown = [];
                }

                shown.Add(month.Month);
            }
        }
    }

    private sealed record Locked(LockedMonth Month, int TargetSheetDefId, bool IsApproved, bool HoldsBindings)
    {
        public int PeriodKey => Month.PeriodKey;
    }
}

/// <summary>A submitted or approved month of a sheet.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="SheetDefId">Sheet of the SOURCE version.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
/// <param name="PeriodKey">Month.</param>
internal readonly record struct LockedMonth(long DocumentId, int SheetDefId, long? SheetCopyId, int PeriodKey);

/// <summary>
/// Whether the target version binds a column both versions have to other results of methodologies. An approved month shows its number
/// through the binding of the version, so another set changes it without any recalculation, in every layout.
/// </summary>
/// <remarks>
/// R4: an approval that holds its bindings (<c>cfg.ApprovedBindingSet</c>) keeps its number, so the refusal through
/// <c>bindingColumns</c> of <see cref="LockedMonthChanges.Find"/> is only for an approval from before the update, which reads the present
/// bindings. A submitted month is calculated again by the move, like one that is not signed. The formulas that read the column are stored
/// in the first month and change in any case.
/// </remarks>
internal static class VersionMigrationBindings
{
    /// <summary>
    /// Bound non-month columns that only the target version has. The first calculation writes the result of the first month, and an
    /// approved month of a year template, which had none, would show it: the same as a new formula. A table that is new itself counts
    /// only with rows of the template, otherwise it is empty.
    /// </summary>
    public static IEnumerable<int> AddedColumns(
        IReadOnlyList<VersionMigrationBinding> bindings, IReadOnlyList<VersionMigrationColumn> columns, TemplateVersionSnapshot target,
        IReadOnlyCollection<int> existingTables)
    {
        var existing = columns.Select(c => c.TargetColumnDefId).ToHashSet();
        var bound = bindings.Select(b => b.ColumnDefId).ToHashSet();
        return target.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables)
            .Where(t => !t.IsDeleted && (existingTables.Contains(t.Id) || t.Rows.Any(r => !r.IsDeleted)))
            .SelectMany(t => t.Columns)
            .Where(c => !c.IsDeleted && !c.IsMonthColumn && bound.Contains(c.Id) && !existing.Contains(c.Id))
            .Select(c => c.Id);
    }

    /// <summary>
    /// Columns of the target version whose active bindings differ from those of their source column: methodology, output and
    /// condition, in the order of the binding id (the largest one wins when two match a cell).
    /// </summary>
    /// <param name="bindings">Active bindings of both versions.</param>
    /// <param name="columns">Pairs of the plan. A column the target adds or splits into months is none of them.</param>
    public static IReadOnlyCollection<int> ChangedColumns(
        IReadOnlyList<VersionMigrationBinding> bindings, IReadOnlyList<VersionMigrationColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(columns);

        var map = columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        var byColumn = bindings.OrderBy(b => b.Id).ToLookup(b => b.ColumnDefId);
        return [.. columns
            .Where(c => !byColumn[c.SourceColumnDefId].Select(b => Content(b, map))
                .SequenceEqual(byColumn[c.TargetColumnDefId].Select(b => Content(b, map)), StringComparer.Ordinal))
            .Select(c => c.TargetColumnDefId)];
    }

    /// <summary>The keys of a condition are column ids of a version: those of the source are read as their target columns.</summary>
    private static string Content(VersionMigrationBinding binding, Dictionary<int, int> map)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var match = binding.MatchJson.Trim();
        try
        {
            using var json = JsonDocument.Parse(match);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                match = string.Join(",", json.RootElement.EnumerateObject()
                    .Select(p => (Key: int.TryParse(p.Name, System.Globalization.NumberStyles.None, invariant, out var id) && map.TryGetValue(id, out var mapped)
                        ? mapped.ToString(invariant)
                        : p.Name, Value: p.Value.GetRawText()))
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => $"{p.Key}:{p.Value}"));
            }
        }
        catch (JsonException)
        {
            // Not JSON: compared as it is.
        }

        return string.Create(invariant, $"{binding.MethodologyId}|{binding.OutputCode.ToUpperInvariant()}|{match}");
    }
}
