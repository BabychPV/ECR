// src/Ecr.Application/Documents/VersionMigration/CellBindingCarry.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>F342: takes the PI bindings of cells along when the move of a project says what their columns have become.</summary>
/// <remarks>
/// The person who moves needs no right to bind: a binding is copied as it is, and no source comes in that the cell did not have. The number of commands
/// does not depend on the number of cells, but for one line of the journal for each new binding.
/// </remarks>
public sealed class CellBindingCarry(
    ICellBindingCarryStore store, ICellFillers fillers, ICellSourceCatalog cellSources, IAuditWriter audit, IClock clock, ICurrentUser currentUser)
{
    /// <summary>What goes along and what does not. Writes nothing.</summary>
    /// <param name="projectId">The project that moves.</param>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">The columns, as the move takes them.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<CellBindingCarryPlan> PlanAsync(
        int projectId, TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(plan);
        var cells = await store.ListAsync(from.TemplateVersionId, to.TemplateVersionId, ct).ConfigureAwait(false);
        if (!cells.Any(c => c.VersionId == from.TemplateVersionId))
        {
            return CellBindingCarryPlan.None;
        }

        var result = CellBindingCarryPlan.Of(
            from, to, plan, cells, await store.OthersOnVersionAsync(projectId, to.TemplateVersionId, ct).ConfigureAwait(false));
        if (result.Carry.Count == 0)
        {
            return result;
        }

        var asked = result.Carry.Select(c => (c.TargetColumnDefId, c.Source.RowKey)).ToList();
        var filled = await fillers.FindCellsAsync(asked, ct).ConfigureAwait(false);
        return result.Without(filled.Select(f => (f.ColumnDefId, f.RowKey!)).ToHashSet(), from);
    }

    /// <summary>
    /// Holds the tables of the new version that get bindings, until the end of the transaction of the move: a person who connects a cell there at the same
    /// time is waited for, and that source stays as it is. Two moves are already kept apart by the lock of the last step of a move.
    /// </summary>
    /// <remarks>
    /// ⛔ Before the move writes to the mappings of the collection: a person who connects a cell or adds a mapping takes the lock first and writes to the
    /// mapping then. In the opposite order the two wait for each other.
    /// </remarks>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">The columns, as the move takes them.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether the source version has bindings at all; without them nothing is held.</returns>
    public async Task<bool> HoldAsync(TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(plan);
        var bound = (await store.ListAsync(from.TemplateVersionId, to.TemplateVersionId, ct).ConfigureAwait(false))
            .Where(c => c.VersionId == from.TemplateVersionId)
            .Select(c => from.ColumnsById.TryGetValue(c.ColumnDefId, out var column) ? column.TableDefId : 0)
            .ToHashSet();

        // In one order for everybody.
        var anyColumn = to.ColumnsById.Values.GroupBy(c => c.TableDefId).ToDictionary(g => g.Key, g => g.Min(c => c.Id));
        foreach (var table in bound.Where(plan.Tables.ContainsKey).Select(t => plan.Tables[t]).Distinct().Where(anyColumn.ContainsKey).Order())
        {
            await fillers.HoldAsync([anyColumn[table]], ct).ConfigureAwait(false);
        }

        return bound.Count > 0;
    }

    /// <summary>Copies the bindings, in the transaction of the move and after <see cref="HoldAsync"/>.</summary>
    /// <param name="projectId">The project that moves.</param>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">The columns, as the move takes them.</param>
    /// <param name="userId">Who moves.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What went along and what did not, as it was under the lock.</returns>
    public async Task<CellBindingCarryPlan> ApplyAsync(
        int projectId, TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(plan);
        var result = await PlanAsync(projectId, from, to, plan, ct).ConfigureAwait(false);
        if (result.Carry.Count == 0)
        {
            return result;
        }

        var made = await store
            .CopyAsync([.. result.Carry.Select(c => (c.Source.BindingId, c.TargetColumnDefId))], userId, clock.UtcNow, ct).ConfigureAwait(false);
        foreach (var row in made)
        {
            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.CellBindingType, row.Binding.Id, CreateCellBindingsHandler.AuditOperation,
                oldJson: null, newJson: IntegrationConfigAudit.Snapshot(CellBindingSupport.ToDto(row)),
                reason: IntegrationConfigAudit.Reason(
                    "integrationAudit.cellBindingCarried", ("column", row.ColumnCode), ("row", row.Binding.RowKey), ("field", row.SourceField)),
                ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>After the commit: the new bindings act on the access and the view at once.</summary>
    /// <param name="to">Target version.</param>
    /// <param name="carried">What <see cref="ApplyAsync"/> returned.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task ForgetAsync(TemplateVersionSnapshot to, CellBindingCarryPlan carried, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(carried);

        // The cache is that of the version, any of its tables names it.
        if (carried.Carry.Count > 0 && to.ColumnsById.TryGetValue(carried.Carry[0].TargetColumnDefId, out var column))
        {
            await cellSources.InvalidateTableAsync(column.TableDefId, ct).ConfigureAwait(false);
        }
    }
}
