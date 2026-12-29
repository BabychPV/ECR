// src/Ecr.Application/Security/LateRows.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>What the rows are read for; decides whether a yearly document leaves the late ones out (<see cref="LateRowRule"/>).</summary>
public enum LateRowsOf
{
    /// <summary>
    /// The month itself: its checks, its content. A late row is left out in every document; the months that are not approved have it.
    /// </summary>
    Month,

    /// <summary>
    /// The table as the user sees or exports it. A yearly document has one page, the table of its first month, and it shows the rows
    /// of the whole year; so a late row is left out only in documents with a table per month.
    /// </summary>
    Page,
}

/// <summary>R4: rows and cells of a month without the rows added after its approval.</summary>
public static class LateRows
{
    /// <summary>
    /// The reason (<c>aud.CellChange.Reason</c>) in the record of a calculated total that leaves the late rows out. A total without it may still
    /// count them (<see cref="ISharedReadChanges.CountedWithLateRowsAsync"/>). The journal on the screen shows it in the language of the reader.
    /// </summary>
    public const string LeftOutReason = "Rows added after approval left out";

    /// <summary>Leaves the late rows out of what was read. One command for all instances, none where no late row is possible.</summary>
    /// <param name="rows">Rows.</param>
    /// <param name="view">What the rows are read for.</param>
    /// <param name="periodKey">Month of the instances.</param>
    /// <param name="rowIds">Rows by instance.</param>
    /// <param name="cells">Cells by instance.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="structure">Version of the instances; for a page of the year, whose tables may hold their months in rows.</param>
    public static async Task<(IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> RowIds, IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> Cells)>
        LeaveOutAsync(
            IRowStore rows,
            LateRowsOf view,
            PeriodKey periodKey,
            IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
            IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cells,
            CancellationToken ct,
            TemplateVersionSnapshot? structure = null)
    {
        var content = await ContentAsync(rows, view, periodKey, rowIds, cells, ct, structure).ConfigureAwait(false);
        return (content.RowIds, content.Cells);
    }

    /// <summary>The same with the columns that were left out: whoever asks for required values does not ask for theirs.</summary>
    /// <param name="rows">Rows.</param>
    /// <param name="view">What the rows are read for.</param>
    /// <param name="periodKey">Month of the instances.</param>
    /// <param name="rowIds">Rows by instance.</param>
    /// <param name="cells">Cells by instance.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="structure">Version of the instances; for a page of the year, whose tables may hold their months in rows.</param>
    public static async Task<MonthContent> ContentAsync(
        IRowStore rows,
        LateRowsOf view,
        PeriodKey periodKey,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cells,
        CancellationToken ct,
        TemplateVersionSnapshot? structure = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(rowIds);
        ArgumentNullException.ThrowIfNull(cells);

        if (rowIds.Count == 0)
        {
            return new MonthContent(rowIds, cells, []);
        }

        var late = await rows.GetLateRowIdsAsync([.. rowIds.Keys], periodKey, view, ct).ConfigureAwait(false);
        if (late.Count > 0)
        {
            rowIds = rowIds.ToDictionary(i => i.Key, i => Without(i.Value, late));
            cells = cells.ToDictionary(i => i.Key, i => Without(i.Value, late));
        }

        var columns = await rows.GetLateColumnsAsync([.. rowIds.Keys], periodKey, view, ct).ConfigureAwait(false);
        return new MonthContent(rowIds, WithoutColumns(cells, columns, periodKey, rowIds, structure), columns);
    }

    /// <summary>The cells of several tables with the late ones empty (<see cref="LateCells"/>).</summary>
    /// <param name="cells">Cells by instance.</param>
    /// <param name="columns">Late columns of the instances.</param>
    /// <param name="periodKey">Month of the instances.</param>
    /// <param name="rowIds">Rows by instance.</param>
    /// <param name="structure">Version of the instances; <c>null</c> - not at hand.</param>
    private static IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> WithoutColumns(
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cells,
        IReadOnlyList<LateColumn> columns,
        PeriodKey periodKey,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
        TemplateVersionSnapshot? structure)
    {
        Dictionary<long, IReadOnlyList<CellRecord>>? result = null;
        foreach (var instance in columns.GroupBy(c => c.TableInstanceId))
        {
            var tableDefId = instance.First().TableDefId;
            var late = LateCells.Of(
                structure?.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == tableDefId), periodKey, [.. instance]);
            var before = cells.GetValueOrDefault(instance.Key) ?? [];
            var after = late.Empty(before, rowIds.GetValueOrDefault(instance.Key) ?? new Dictionary<string, long>());
            if (!ReferenceEquals(before, after))
            {
                (result ??= new Dictionary<long, IReadOnlyList<CellRecord>>(cells))[instance.Key] = after;
            }
        }

        return result ?? cells;
    }

    /// <summary>
    /// The live rows of one table as its page shows them: for the sums, the filter and the manual cells of a table that is read in
    /// pages. They have to count the rows <c>GetTableSliceHandler</c> shows, or their token never matches that of the page.
    /// </summary>
    /// <param name="rows">Rows.</param>
    /// <param name="router">Month columns; <c>null</c> only in tests.</param>
    /// <param name="table">Table.</param>
    /// <param name="instance">Its instance; a copy of a sheet has rows of its own and no late ones.</param>
    /// <param name="yearLayout">The page is one of a whole year: it shows the late rows, and its sums leave them out (<see cref="PageRows.NotCounted"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<PageRows> OfPageAsync(
        IRowStore rows, IMonthColumnRouter? router, TableDef table, TableInstanceRef instance, bool yearLayout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(instance);

        var period = new PeriodKey(instance.PeriodKey);
        var live = await rows.GetRowIdsAsync(instance.TableInstanceId, period, ct).ConfigureAwait(false);
        var cells = await CellsOfPageAsync(rows, table, instance, ct).ConfigureAwait(false);
        if (router is not { Enabled: true } || instance.SheetCopyId is not null || instance.HasApprovedSheet == false || !router.AppliesToTable(table))
        {
            return new PageRows(live, live.Count, new HashSet<long>(), cells);
        }

        var late = await rows
            .GetLateRowIdsAsync([instance.TableInstanceId], period, yearLayout ? LateRowsOf.Month : LateRowsOf.Page, ct)
            .ConfigureAwait(false);
        return yearLayout
            ? new PageRows(live, live.Count, new HashSet<long>(), cells) { NotCounted = late }
            : new PageRows(late.Count == 0 ? live : Without(live, late), live.Count, late, cells);
    }

    /// <summary>The late rows of several tables of a year page, which the page and its files show and the sums of the month leave out. One command.</summary>
    /// <param name="rows">Rows.</param>
    /// <param name="tableInstanceIds">Tables; none - no command.</param>
    /// <param name="period">Month of the page.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlySet<long>> NotCountedAsync(
        IRowStore rows, IReadOnlyList<long> tableInstanceIds, PeriodKey period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        return tableInstanceIds.Count == 0
            ? new HashSet<long>()
            : await rows.GetLateRowIdsAsync(tableInstanceIds, period, LateRowsOf.Month, ct).ConfigureAwait(false) ?? new HashSet<long>();
    }

    /// <summary>
    /// F13: whether a sum of the column leaves the late rows out on the page of a year: it is a column of the page's own month, which is approved, or
    /// of no month. In the columns of the other months the row counts.
    /// </summary>
    /// <param name="column">Column.</param>
    /// <param name="periodKey">Month of the page: the first one of the year.</param>
    public static bool AreLeftOutOf(ColumnDef column, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(column);
        return !column.IsMonthColumn || column.MonthNumber == periodKey % 100;
    }

    /// <summary>The late columns of one table as its page shows them. One command, and none where the
    /// instance says that no approval has any (<see cref="TableInstanceRef.HasLateColumns"/>): so it is in almost every document.</summary>
    /// <param name="rows">Rows.</param>
    /// <param name="table">Table.</param>
    /// <param name="instance">Its instance; a copy of a sheet has an approval of its own.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<LateCells> CellsOfPageAsync(IRowStore rows, TableDef table, TableInstanceRef instance, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(instance);

        var period = new PeriodKey(instance.PeriodKey);
        if (instance.HasLateColumns == false)
        {
            return LateCells.Of(table, period, []);
        }

        return LateCells.Of(
            table, period, await rows.GetLateColumnsAsync([instance.TableInstanceId], period, LateRowsOf.Page, ct).ConfigureAwait(false));
    }

    /// <summary>The rows without the late ones.</summary>
    /// <param name="rowIds">Row key to id.</param>
    /// <param name="late">Late rows.</param>
    public static IReadOnlyDictionary<string, long> Without(IReadOnlyDictionary<string, long> rowIds, IReadOnlySet<long> late)
        => rowIds.Where(r => !late.Contains(r.Value)).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);

    /// <summary>The cells without those of the late rows.</summary>
    /// <param name="cells">Cells.</param>
    /// <param name="late">Late rows.</param>
    public static IReadOnlyList<CellRecord> Without(IReadOnlyList<CellRecord> cells, IReadOnlySet<long> late)
        => [.. cells.Where(c => !late.Contains(c.Address.TableRowId))];
}

/// <summary>Rows of a table as its page shows them.</summary>
/// <param name="Shown">Row key to row id, without the late rows.</param>
/// <param name="Live">Number of the live rows, the late ones included: what the table itself says.</param>
/// <param name="Late">Ids of the late rows.</param>
/// <param name="Columns">Late columns: which cells of the shown rows are empty.</param>
public sealed record PageRows(IReadOnlyDictionary<string, long> Shown, int Live, IReadOnlySet<long> Late, LateCells Columns)
{
    /// <summary>Late rows the page of a year shows: they are in no sum of their month (<see cref="LateRows.AreLeftOutOf"/>).</summary>
    public IReadOnlySet<long> NotCounted { get; init; } = new HashSet<long>();
}

/// <summary>What a month or its page consists of: without the late rows, with the late columns empty.</summary>
/// <param name="RowIds">Rows by instance.</param>
/// <param name="Cells">Cells by instance.</param>
/// <param name="Late">The columns that came after an approval; the page of a year may keep their value for the open months.</param>
public sealed record MonthContent(
    IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> RowIds,
    IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> Cells,
    IReadOnlyList<LateColumn> Late)
{
    /// <summary>The columns of an instance the month was approved without.</summary>
    /// <param name="tableInstanceId">Table instance.</param>
    public IReadOnlySet<int> LateColumnsOf(long tableInstanceId)
        => Late.Count == 0
            ? NoColumns
            : Late.Where(c => c.IsLeftOut && c.TableInstanceId == tableInstanceId).Select(c => c.ColumnDefId).ToHashSet();

    private static readonly IReadOnlySet<int> NoColumns = new HashSet<int>();
}
