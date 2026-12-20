// src/Ecr.Application/Ports/IColumnPathMapper.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Translation of a <c>ColumnDefId</c> of one template version into the Id of the same column in another version — by the path
/// "sheet code → table code → column code" (C1, template version clone and methodology keys).
/// </summary>
/// <remarks>
/// ⚠ Rules and mandatory inputs of a published methodology version are keyed by the <c>ColumnDefId</c> of the template version
/// they were written in, while the methodology version itself is immutable and is chosen by TIME, not by template version. So the Ids in storage
/// stay, and on READ they are translated to the columns of the document's version. Identity by codes is the same as in
/// the project transfer between versions (<c>VersionMigrationPlanner</c>) and in the version clone.
/// </remarks>
public interface IColumnPathMapper
{
    /// <summary>Finds in the target version the columns with the same paths as the named columns.</summary>
    /// <param name="sourceColumnIds">Ids of columns from methodology rules/requirements (of any template version).</param>
    /// <param name="targetTemplateVersionId">Template version the document lives in.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// For each column that has a counterpart in the target version (not deleted) — its Id; a column of the target version
    /// maps to itself. Columns without a counterpart (the path changed or was deleted, unknown Id) are
    /// ABSENT from the result — the caller must handle this explicitly, not silently.
    /// </returns>
    public Task<IReadOnlyDictionary<int, int>> MapToVersionAsync(
        IReadOnlyCollection<int> sourceColumnIds, int targetTemplateVersionId, CancellationToken ct);

    /// <summary>Template versions that the named tables belong to (via the sheet).</summary>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Table → template version; an unknown table is absent from the result.</returns>
    public Task<IReadOnlyDictionary<int, int>> GetTemplateVersionsOfTablesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// V-4: the "lineage" of columns — the Ids of THE SAME column (path "sheet → table → column") in all versions of its template
    /// plus the sources of <c>cfg.ColumnRename</c> pairs that lead to any of them (transitively). For readers of the
    /// <c>aud.CellChange</c> log, which after a project transfer stays on the Id of the old version (the log is immutable).
    /// </summary>
    /// <param name="columnIds">Columns (usually — the visible columns of the document's current version).</param>
    /// <param name="documentId">
    /// ✎ B127: the document the lineage is read for — only renames applied by the transfer of ITS project are taken
    /// (plus stale global ones written before B127). <c>null</c> — all template pairs (without a document).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// For each named column — a non-empty list that includes the column itself (an unknown Id — only itself).
    /// A column with the same code in ANOTHER table or sheet is not part of the lineage.
    /// </returns>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> LineageAsync(
        IReadOnlyCollection<int> columnIds, long? documentId, CancellationToken ct);

    /// <summary>
    /// ✎ B102: the "lineage" of tables — the Ids of THE SAME table (path "sheet → table") in all versions of its template plus
    /// tables from which <c>cfg.ColumnRename</c> pairs lead into the columns of any of them (a table rename during
    /// transfer, transitively) — the same source as in <see cref="LineageAsync"/>. For the <c>aud.RowChange</c>
    /// row log, which after a transfer stays on the <c>TableDefId</c> of the old version.
    /// </summary>
    /// <param name="tableIds">Tables (usually — the visible tables of a sheet of the document's current version).</param>
    /// <param name="documentId">✎ B127: as in <see cref="LineageAsync"/> — only the renames of the document's project.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// For each named table — a non-empty list that includes the table itself (an unknown Id — only itself).
    /// A table with the same code on ANOTHER sheet is not part of the lineage.
    /// </returns>
    /// <remarks>The default implementation — without lineage (each table only itself); the real one — <c>ColumnPathMapper</c>.</remarks>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> TableLineageAsync(
        IReadOnlyCollection<int> tableIds, long? documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableIds);
        return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(
            tableIds.Distinct().ToDictionary(id => id, id => (IReadOnlyList<int>)[id]));
    }
}
