// src/Ecr.Infrastructure/Persistence/CellBindingCarryStore.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICellBindingCarryStore"/>.</summary>
/// <param name="db">Context.</param>
public sealed class CellBindingCarryStore(EcrDbContext db) : ICellBindingCarryStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<PiCell>> ListAsync(int sourceVersionId, int targetVersionId, CancellationToken ct)
        => await (
                from b in db.CellSourceBindings.AsNoTracking()
                join t in db.TableDefs.AsNoTracking() on b.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
                join e in db.SourceEntities.AsNoTracking() on m.SourceEntityId equals e.Id
                where (s.TemplateVersionId == sourceVersionId && b.IsActive) || s.TemplateVersionId == targetVersionId
                orderby b.Id
                select new PiCell(s.TemplateVersionId, b.Id, b.ColumnDefId, b.RowKey, b.EntityFieldMapId, b.IsActive, e.Code + " / " + m.SourceField))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// Neither the version of today nor that of one period alone: a binding acts in every month that stands on its version. So every version a project
    /// stands on counts: the present one, for the months to come and for a project without steps, and each step of its timeline, for the months behind.
    /// </remarks>
    public Task<bool> OthersOnVersionAsync(int projectId, int versionId, CancellationToken ct)
        => (from v in db.TemplateVersions.AsNoTracking()
            where v.Id == versionId
            from p in db.Projects.AsNoTracking()
            where p.Id != projectId
                  && ((p.TemplateVersionId == versionId && db.Documents.Any(d => d.ProjectId == p.Id && (d.TemplateId == null || d.TemplateId == v.TemplateId)))
                      || ((db.ProjectTemplates.Any(t => t.ProjectId == p.Id && t.CurrentTemplateVersionId == versionId)
                           || db.ProjectTemplateVersions.Any(t => t.ProjectId == p.Id && t.TemplateVersionId == versionId))
                          && db.Documents.Any(d => d.ProjectId == p.Id && (d.TemplateId == v.TemplateId || d.TemplateId == null))))
            select p.Id)
            .AnyAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellBindingRow>> CopyAsync(
        IReadOnlyCollection<(int BindingId, int ColumnDefId)> cells, int userId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        var asked = JsonSerializer.Serialize(cells.Select(c => new { b = c.BindingId, c = c.ColumnDefId }));
        var last = await db.CellSourceBindings.AsNoTracking().MaxAsync(b => (int?)b.Id, ct).ConfigureAwait(false) ?? 0;
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO ext.CellSourceBinding
                (EntityFieldMapId, TableDefId, ColumnDefId, RowKey, Aggregation, IsStep, WindowKind,
                 StartMonthOffset, StartDay, StartHour, EndMonthOffset, EndDay, EndHour,
                 AllowManualOverride, IsActive, CreatedByUserId, CreatedAt, ModifiedAt)
            SELECT b.EntityFieldMapId, c.TableDefId, c.Id, b.RowKey, b.Aggregation, b.IsStep, b.WindowKind,
                   b.StartMonthOffset, b.StartDay, b.StartHour, b.EndMonthOffset, b.EndDay, b.EndHour,
                   b.AllowManualOverride, CAST(1 AS bit), {userId}, {at}, {at}
              FROM OPENJSON({asked}) WITH (b int, c int) AS x
              JOIN ext.CellSourceBinding AS b ON b.Id = x.b AND b.IsActive = 1
              JOIN cfg.ColumnDef AS c ON c.Id = x.c AND c.IsDeleted = 0
             WHERE NOT EXISTS (SELECT 1 FROM ext.CellSourceBinding AS d WHERE d.ColumnDefId = c.Id AND d.RowKey = b.RowKey)
            """,
            ct).ConfigureAwait(false);

        // Nobody else adds a binding to these columns now: the caller holds their tables (ICellFillers.HoldAsync).
        var columns = cells.Select(c => c.ColumnDefId).Distinct().ToList();
        return await (
                from b in db.CellSourceBindings.AsNoTracking()
                where b.Id > last && b.IsActive && columns.Contains(b.ColumnDefId)
                join c in db.ColumnDefs.AsNoTracking() on b.ColumnDefId equals c.Id
                join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
                orderby b.Id
                select new CellBindingRow(b, c.Code, c.MonthNumber, m.SourceEntityId, m.SourceField, m.IsActive))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
