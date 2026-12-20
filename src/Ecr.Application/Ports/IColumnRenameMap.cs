namespace Ecr.Application.Ports;

/// <summary>
/// Stored map of column renames between template versions (<c>cfg.ColumnRename</c>, RPT-STABLE Part B): an alias by which
/// a cross-period formula at the version boundary finds a column whose code changed. ✎ R-2: the map also carries pairs of ALL columns of a table
/// whose code was changed by the transfer map (<c>tableRenames</c>) — they are used to find the counterpart table.
/// </summary>
public interface IColumnRenameMap
{
    /// <summary>Pairs "old column → new" and reverse ones (scope read: the map is small, read once per project).</summary>
    /// <param name="documentId">
    /// ✎ B127: the document the map is read for — only pairs applied by the transfer of ITS project (plus stale
    /// global ones written before B127). <c>null</c> — all pairs.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task<(IReadOnlyDictionary<int, int> Forward, IReadOnlyDictionary<int, int> Backward)> GetAsync(
        long? documentId, CancellationToken ct);
}
