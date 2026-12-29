// src/Ecr.Application/Ports/ICellBindingCarryStore.cs
namespace Ecr.Application.Ports;

/// <summary>A cell of a version of the template and the PI source it is bound to (<c>ext.CellSourceBinding</c>).</summary>
/// <param name="VersionId">Version of the template.</param>
/// <param name="BindingId">Binding.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="RowKey">Row of the template.</param>
/// <param name="FieldMapId">The mapping that collects the tag.</param>
/// <param name="IsActive"><c>false</c> - somebody removed the binding.</param>
/// <param name="Address">Source entity and field, for a person.</param>
public sealed record PiCell(int VersionId, int BindingId, int ColumnDefId, string RowKey, int FieldMapId, bool IsActive, string Address);

/// <summary>F342: the PI bindings of cells when a project moves to another version of the template.</summary>
public interface ICellBindingCarryStore
{
    /// <summary>The active bindings of the source version and all bindings of the target version, removed ones too. One command.</summary>
    /// <param name="sourceVersionId">The version the project is on.</param>
    /// <param name="targetVersionId">The version it moves to.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<PiCell>> ListAsync(int sourceVersionId, int targetVersionId, CancellationToken ct);

    /// <summary>
    /// Whether another project has documents on the version, today or in some of its months. A binding belongs to the version, so a new one would fill
    /// the cells of that project too. One command.
    /// </summary>
    /// <param name="projectId">The project that moves.</param>
    /// <param name="versionId">Version.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> OthersOnVersionAsync(int projectId, int versionId, CancellationToken ct);

    /// <summary>
    /// Copies bindings to other columns, everything but the column as it is. The former binding stays: the months on the old version are filled by it. A cell
    /// that has a binding already, a removed one too, gets none.
    /// </summary>
    /// <param name="cells">Binding and its new column.</param>
    /// <param name="userId">Who moves.</param>
    /// <param name="at">When (UTC, from <c>IClock</c>).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The new bindings.</returns>
    public Task<IReadOnlyList<CellBindingRow>> CopyAsync(
        IReadOnlyCollection<(int BindingId, int ColumnDefId)> cells, int userId, DateTime at, CancellationToken ct);
}
