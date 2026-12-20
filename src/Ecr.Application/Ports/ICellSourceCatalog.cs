using Ecr.Application.Documents.CellSources;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-603 (step 5): reading cell bindings to PI and the latest PI values for access, writing and the document slice.
/// </summary>
/// <remarks>
/// ⚡ Performance requirement (human 18.12, thousands of documents): version bindings come from the version-derived cache (one read per
/// version per revision window, a table without bindings pays nothing); values — in ONE query per instance × period by
/// the key <c>PK_CellSourceValue (TableInstanceId, PeriodKey, BindingId)</c>.
/// </remarks>
public interface ICellSourceCatalog
{
    /// <summary>Active bindings of a template version (version-derived cache; "none" lives no longer than the revision window).</summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Set of bindings; <see cref="CellSourceBindingSet.None"/> — none.</returns>
    public Task<CellSourceBindingSet> ForVersionAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Latest PI values of all bindings of a table instance for a period — one query.</summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Period key.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Binding → value.</returns>
    public Task<IReadOnlyDictionary<int, CellSourceValueFact>> ReadValuesAsync(
        long tableInstanceId, int periodKey, CancellationToken ct);

    /// <summary>
    /// PI values of bindings for returning cells to PI — in the CURRENT transaction, with the value rows locked until
    /// the commit (<c>UPDLOCK, HOLDLOCK</c>): a sync collapse that updates the same value waits for the return's commit and then
    /// writes the cell itself (the mark is already gone) — the cell does not stay with the old number.
    /// </summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Period key.</param>
    /// <param name="bindingIds">Bindings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Binding → value; bindings without a stored value are absent.</returns>
    public Task<IReadOnlyDictionary<int, decimal?>> LockValuesAsync(
        long tableInstanceId, int periodKey, IReadOnlyCollection<int> bindingIds, CancellationToken ct);

    /// <summary>
    /// Drops the cache of bindings of the version that owns the table (together with the version snapshot — <see cref="IMetadataCache.InvalidateAsync"/>):
    /// a new, changed or deactivated binding takes effect for access and the slice immediately, not after the revision window. Called by the binding
    /// handlers AFTER the commit.
    /// </summary>
    /// <param name="tableDefId">Binding table.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task InvalidateTableAsync(int tableDefId, CancellationToken ct);
}
