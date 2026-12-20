// src/Ecr.Application/Ports/ICellSourceBindingStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-603: store of bindings of a monthly column cell to PI (<c>ext.CellSourceBinding</c>) for the configuration API.
/// </summary>
/// <remarks>
/// ⚠ Bindings are template-level: records are tiny (up to 12 per row), so writing uses plain EF. Reads are untracked
/// and one query per table (<c>IX_CellSourceBinding_Table</c>): the slice and the sync will read through the same index.
/// </remarks>
public interface ICellSourceBindingStore
{
    /// <summary>Template table (untracked); deleted or missing — <c>null</c>.</summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<TableDef?> FindTableAsync(int tableDefId, CancellationToken ct);

    /// <summary>Columns by identifiers (untracked, without deleted); missing ones are not returned in the dictionary.</summary>
    /// <param name="ids">Columns.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<int, ColumnDef>> FindColumnsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// Active bindings of a table with the column code and month and the mapping entity and field — ONE query (no N+1), ordered by
    /// column and row.
    /// </summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CellBindingRow>> ListActiveAsync(int tableDefId, CancellationToken ct);

    /// <summary>One binding with the same data as in the list; none — <c>null</c>.</summary>
    /// <param name="id">Binding.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CellBindingRow?> FindRowAsync(int id, CancellationToken ct);

    /// <summary>Binding for modification (tracked); none — <c>null</c>.</summary>
    /// <param name="id">Binding.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CellSourceBinding?> FindAsync(int id, CancellationToken ct);

    /// <summary>Columns from this list in which the row's cell is already occupied by an ACTIVE binding.</summary>
    /// <param name="columnDefIds">Columns.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<int>> TakenColumnsAsync(IReadOnlyCollection<int> columnDefIds, string rowKey, CancellationToken ct);

    /// <summary>
    /// Columns from this list in which the row's cell is already addressed by a field mapping (<c>ext.EntityFieldMap</c> with
    /// <c>TargetColumnDefId</c> and <c>TargetRowKey</c>, any state — a paused one addresses it too).
    /// </summary>
    /// <param name="columnDefIds">Columns.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<int>> LegacyMappedColumnsAsync(IReadOnlyCollection<int> columnDefIds, string rowKey, CancellationToken ct);

    /// <summary>Mapping of a (entity, field) pair — <c>UQ_EntityFieldMap</c>; none — <c>null</c>. Untracked.</summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="sourceField">Field.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<EntityFieldMap?> FindFieldMapAsync(int sourceEntityId, string sourceField, CancellationToken ct);

    /// <summary>
    /// Creates bindings with one save (EF batches the inserts). Losing the race on <c>UQ_CellSourceBinding_Cell</c> gives the
    /// same <c>409 bindingCellTaken</c> refusal as the handler's check.
    /// </summary>
    /// <param name="bindings">New bindings.</param>
    /// <param name="ct">Cancellation.</param>
    public Task AddRangeAsync(IReadOnlyList<CellSourceBinding> bindings, CancellationToken ct);

    /// <summary>Saves changes to a tracked binding.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task SaveAsync(CancellationToken ct);

    /// <summary>
    /// Time zone of the project with the smallest Id in whose documents the table already exists (a table instance); none — <c>null</c>.
    /// </summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<string?> ProjectTimeZoneOfTableAsync(int tableDefId, CancellationToken ct);

    /// <summary>
    /// Whether the template table has a row with this key (<c>cfg.RowDef</c>, not deleted) — one query.
    /// </summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> TemplateRowExistsAsync(int tableDefId, string rowKey, CancellationToken ct);

    /// <summary>
    /// Distinct "time zone, state" pairs of the installation's projects — for the site time zone
    /// (<see cref="Ecr.Application.Security.RoleValidityCalendar.SiteZoneOf"/>).
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<(string Zone, ProjectStatus Status)>> ProjectZonesAsync(CancellationToken ct);

    /// <summary>
    /// Deactivates (<c>IsActive = 0</c>) active bindings of a version whose cell disappeared from the structure: the sheet, table or column
    /// were soft-deleted, or there is no (non-deleted) row with this <c>RowKey</c> in the table. ONE <c>UPDATE</c> per version.
    /// </summary>
    /// <remarks>
    /// ✎ D-603: called by the draft structure deletion handlers (sheet, table, column, row) in their own transaction after
    /// saving. ⛔ The convention is DEACTIVATION, not refusal (unlike bindings to permits, <c>PermitSheetBindingGuard</c>):
    /// a binding is a setting of a cell that was just deliberately removed; there are no documents on a draft, and no values on its
    /// bindings either, so deactivation loses nothing, while a refusal would force removing bindings by hand first. Consistent with
    /// the clone, which does not carry a binding over to a deleted target (<c>TemplateVersionStore.CopyCellBindingsAsync</c>), and with
    /// <c>cfg.CalculationBinding</c>/<c>cfg.MonthInputAlias</c>, which the clone also skips. A column cannot be turned into a calculated one
    /// (the column type is immutable — <c>columnDataTypeImmutable</c>), so this case is not needed separately.
    /// </remarks>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="at">When (UTC).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many bindings were deactivated.</returns>
    public Task<int> DeactivateDetachedAsync(int templateVersionId, DateTime at, CancellationToken ct);
}

/// <summary>Binding with what the response needs: column code and month, entity, field and mapping state.</summary>
/// <param name="Binding">Binding (untracked).</param>
/// <param name="ColumnCode">Column code.</param>
/// <param name="MonthNumber">Column month.</param>
/// <param name="SourceEntityId">Source entity of the mapping.</param>
/// <param name="SourceField">Mapping field.</param>
/// <param name="FieldMapIsActive">Whether the mapping collects (not paused).</param>
public sealed record CellBindingRow(
    CellSourceBinding Binding,
    string ColumnCode,
    byte? MonthNumber,
    int SourceEntityId,
    string SourceField,
    bool FieldMapIsActive);
