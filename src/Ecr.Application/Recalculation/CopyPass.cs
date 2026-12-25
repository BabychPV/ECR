// src/Ecr.Application/Recalculation/CopyPass.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// fx-copy-reads-edited-sheet: one pass over the copies of sheets that read an edited sheet. The originals are the same for every copy, and the
/// tables of all copies are known at the start, so the first copy reads for all of them.
/// </summary>
/// <remarks>
/// Lives as long as the pass. A copy writes only its own tables and reads no other copy, so nothing read here gets old by what the pass itself
/// writes. An edit of a person while it runs may be missed by the copies after the first one: that edit has a job of its own, which waits for
/// this one and works them out again.
/// </remarks>
/// <param name="readers">Formulas that read what has changed.</param>
/// <param name="copyIds">The copies of the pass.</param>
/// <param name="shared">Reads of the job.</param>
/// <param name="rowStore">Rows.</param>
/// <param name="cellStore">Cells.</param>
internal sealed class CopyPass(
    IReadOnlySet<int> readers, IReadOnlySet<long> copyIds, RecalculationSharedLoad shared, IRowStore rowStore, ICellStore cellStore)
{
    private readonly Dictionary<long, IReadOnlyDictionary<string, long>> _rowIds = [];
    private readonly Dictionary<long, IReadOnlyList<CellRecord>> _cells = [];
    private readonly HashSet<long> _rowsAsked = [];
    private readonly HashSet<long> _cellsAsked = [];
    private readonly Dictionary<string, object?> _once = new(StringComparer.Ordinal);

    /// <summary>Formulas that read what has changed.</summary>
    public IReadOnlySet<int> Readers { get; } = readers;

    /// <summary>Reads of the job.</summary>
    public RecalculationSharedLoad Shared { get; } = shared;

    /// <summary>Rows of the wanted tables; those of the other copies of the pass come with them.</summary>
    /// <param name="wanted">Tables this copy needs.</param>
    /// <param name="ofMonth">All tables of the month.</param>
    /// <param name="tableDefIds">Definitions the formulas read; <c>null</c> - all.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>> RowIdsAsync(
        IEnumerable<long> wanted, IReadOnlyList<TableInstanceRef> ofMonth, IReadOnlySet<int>? tableDefIds, PeriodKey periodKey, CancellationToken ct)
        => ReadAsync(_rowIds, _rowsAsked, wanted, ofMonth, tableDefIds, ids => rowStore.GetRowIdsBatchAsync(ids, periodKey, ct));

    /// <summary>Cells of the wanted tables; those of the other copies of the pass come with them.</summary>
    /// <param name="wanted">Tables this copy needs.</param>
    /// <param name="ofMonth">All tables of the month.</param>
    /// <param name="tableDefIds">Definitions the formulas read; <c>null</c> - all.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> CellsAsync(
        IEnumerable<long> wanted, IReadOnlyList<TableInstanceRef> ofMonth, IReadOnlySet<int>? tableDefIds, PeriodKey periodKey, CancellationToken ct)
        => ReadAsync(_cells, _cellsAsked, wanted, ofMonth, tableDefIds, ids => cellStore.ReadSlicesAsync(ids, periodKey, ct));

    /// <summary>What does not depend on the copy: the first one reads it.</summary>
    /// <typeparam name="T">What is read.</typeparam>
    /// <param name="what">Its name within the pass.</param>
    /// <param name="read">How it is read.</param>
    public async Task<T> OnceAsync<T>(string what, Func<Task<T>> read)
    {
        if (_once.TryGetValue(what, out var known))
        {
            return (T)known!;
        }

        var value = await read().ConfigureAwait(false);
        _once[what] = value;
        return value;
    }

    private async Task<IReadOnlyDictionary<long, T>> ReadAsync<T>(
        Dictionary<long, T> known, HashSet<long> asked, IEnumerable<long> wanted, IReadOnlyList<TableInstanceRef> ofMonth,
        IReadOnlySet<int>? tableDefIds, Func<IReadOnlyList<long>, Task<IReadOnlyDictionary<long, T>>> read)
    {
        var missing = wanted.Where(id => !asked.Contains(id)).ToHashSet();
        if (missing.Count == 0)
        {
            return known;
        }

        missing.UnionWith(ofMonth
            .Where(i => (i.SheetCopyId is not { } copyId || copyIds.Contains(copyId))
                        && tableDefIds?.Contains(i.TableDefId) != false && !asked.Contains(i.TableInstanceId))
            .Select(i => i.TableInstanceId));
        foreach (var (id, value) in await read([.. missing.Order()]).ConfigureAwait(false))
        {
            known[id] = value;
        }

        asked.UnionWith(missing);
        return known;
    }
}
