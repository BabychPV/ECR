// src/Ecr.Infrastructure/Persistence/CellSourceBindingStore.cs
using Ecr.Application.Ports;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-603: implementation of <see cref="ICellSourceBindingStore"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ Reading - without tracking and in one query (table bindings with the column and mapping - a JOIN, not N+1); the filter
/// <c>IsActive = 1</c> and <c>TableDefId</c> is served by the filtered <c>IX_CellSourceBinding_Table</c>.
/// </remarks>
public sealed class CellSourceBindingStore(EcrDbContext db) : ICellSourceBindingStore
{
    /// <summary>
    /// Bound of the "time zone, state" pairs for the site time zone: there are a handful of time zones per installation, five states; the rule only needs to know
    /// whether the time zone of the non-draft projects is a single one.
    /// </summary>
    private const int MaxZonePairs = 64;

    /// <inheritdoc />
    public Task<TableDef?> FindTableAsync(int tableDefId, CancellationToken ct)
        => db.TableDefs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tableDefId && !t.IsDeleted, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, ColumnDef>> FindColumnsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
        => await db.ColumnDefs
            .AsNoTracking()
            .Where(c => ids.Contains(c.Id) && !c.IsDeleted)
            .ToDictionaryAsync(c => c.Id, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellBindingRow>> ListActiveAsync(int tableDefId, CancellationToken ct)
        => await Rows(db.CellSourceBindings.AsNoTracking().Where(b => b.TableDefId == tableDefId && b.IsActive))
            .OrderBy(r => r.ColumnOrdinal)
            .ThenBy(r => r.Binding.RowKey)
            .Select(r => new CellBindingRow(r.Binding, r.ColumnCode, r.MonthNumber, r.SourceEntityId, r.SourceField, r.FieldMapIsActive))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<CellBindingRow?> FindRowAsync(int id, CancellationToken ct)
        => Rows(db.CellSourceBindings.AsNoTracking().Where(b => b.Id == id))
            .Select(r => new CellBindingRow(r.Binding, r.ColumnCode, r.MonthNumber, r.SourceEntityId, r.SourceField, r.FieldMapIsActive))
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public Task<CellSourceBinding?> FindAsync(int id, CancellationToken ct)
        => db.CellSourceBindings.FirstOrDefaultAsync(b => b.Id == id, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> TakenColumnsAsync(
        IReadOnlyCollection<int> columnDefIds, string rowKey, CancellationToken ct)
        => await db.CellSourceBindings
            .AsNoTracking()
            .Where(b => b.IsActive && b.RowKey == rowKey && columnDefIds.Contains(b.ColumnDefId))
            .Select(b => b.ColumnDefId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> LegacyMappedColumnsAsync(
        IReadOnlyCollection<int> columnDefIds, string rowKey, CancellationToken ct)
        => await db.EntityFieldMaps
            .AsNoTracking()
            .Where(m => m.TargetColumnDefId != null && columnDefIds.Contains(m.TargetColumnDefId.Value) && m.TargetRowKey == rowKey)
            .Select(m => m.TargetColumnDefId!.Value)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<EntityFieldMap?> FindFieldMapAsync(int sourceEntityId, string sourceField, CancellationToken ct)
        => db.EntityFieldMaps.AsNoTracking()
            .FirstOrDefaultAsync(m => m.SourceEntityId == sourceEntityId && m.SourceField == sourceField, ct);

    /// <inheritdoc />
    public async Task AddRangeAsync(IReadOnlyList<CellSourceBinding> bindings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        db.CellSourceBindings.AddRange(bindings);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.ViolatesIndex(ex, "'UQ_CellSourceBinding_Cell'"))
        {
            // ⛔ The handler check (TakenColumnsAsync) reads without a lock: two simultaneous bindings of the same cell
            // both pass it, the second is rejected by the index - the same refusal as the check gives, not a bare 500.
            foreach (var binding in bindings)
            {
                db.Entry(binding).State = EntityState.Detached;
            }

            var first = bindings[0];
            var code = await db.ColumnDefs.AsNoTracking()
                .Where(c => c.Id == first.ColumnDefId)
                .Select(c => c.Code)
                .FirstAsync(ct)
                .ConfigureAwait(false);

            throw CreateCellBindingsHandler.CellTaken(code, first.RowKey);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 547 } sql
                                           && sql.Message.Contains("\"FK_CSB_Map\"", StringComparison.Ordinal))
        {
            // ⛔ The mapping that the handler found without a lock was deleted meanwhile (RemoveFieldMapAsync holds its XLOCK until
            // commit): the same 404 as for a request to a missing mapping, not 500. A retry creates a new mapping.
            foreach (var binding in bindings)
            {
                db.Entry(binding).State = EntityState.Detached;
            }

            throw new Ecr.Application.Errors.NotFoundException(
                Ecr.Domain.Errors.ErrorCodes.SourceEntityNotFound,
                $"Mapping {bindings[0].EntityFieldMapId} no longer exists.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.fieldMap",
                    ["fieldMapId"] = bindings[0].EntityFieldMapId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }
    }

    /// <inheritdoc />
    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    /// <inheritdoc />
    public Task<string?> ProjectTimeZoneOfTableAsync(int tableDefId, CancellationToken ct)
        // The time zone is a property of the project, not of the template version: we take the projects in whose documents the table already exists
        // (the same "table → instance → document" path that the sync writes through). None - null: the handler takes the site time zone.
        => (from t in db.TableInstances.AsNoTracking().OriginalOnly()
            where t.TableDefId == tableDefId
            join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
            join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
            orderby p.Id
            select p.TimeZoneId)
           .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ A binding is not deleted but deactivated (as in <c>DELETE /cell-bindings/{id}</c>): values
    /// and marks may refer to it. A deactivated binding is not copied into the next clone and is not read by the sync.
    /// </remarks>
    public Task<int> DeactivateDetachedAsync(int templateVersionId, DateTime at, CancellationToken ct)
        => db.Database.ExecuteSqlAsync(
            $"""
            UPDATE b SET IsActive = 0, ModifiedAt = {at}
              FROM ext.CellSourceBinding AS b
              JOIN cfg.TableDef AS t ON t.Id = b.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId AND s.TemplateVersionId = {templateVersionId}
              JOIN cfg.ColumnDef AS c ON c.Id = b.ColumnDefId
             WHERE b.IsActive = 1
               AND (s.IsDeleted = 1 OR t.IsDeleted = 1 OR c.IsDeleted = 1
                    OR NOT EXISTS (SELECT 1 FROM cfg.RowDef AS r
                                    WHERE r.TableDefId = b.TableDefId AND r.RowKey = b.RowKey AND r.IsDeleted = 0));
            """,
            ct);

    /// <inheritdoc />
    public Task<bool> TemplateRowExistsAsync(int tableDefId, string rowKey, CancellationToken ct)
        => db.RowDefs.AsNoTracking()
            .AnyAsync(r => r.TableDefId == tableDefId && r.RowKeyValue == rowKey && !r.IsDeleted, ct);

    /// <inheritdoc />
    public Task<int?> FindRowUnitIdAsync(int tableDefId, string rowKey, CancellationToken ct)
        => db.RowDefs.AsNoTracking()
            .Where(r => r.TableDefId == tableDefId && r.RowKeyValue == rowKey && !r.IsDeleted)
            .Select(r => r.UnitId)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public Task<bool> FieldMapHasBindingsAsync(int fieldMapId, CancellationToken ct)
        => db.CellSourceBindings.AsNoTracking().AnyAsync(b => b.EntityFieldMapId == fieldMapId && b.IsActive, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Zone, ProjectStatus Status)>> ProjectZonesAsync(CancellationToken ct)
    {
        var rows = await db.Projects.AsNoTracking()
            .Select(p => new { p.TimeZoneId, p.Status })
            .Distinct()
            .OrderBy(p => p.TimeZoneId)
            .Take(MaxZonePairs)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Select(r => (r.TimeZoneId, r.Status)).ToList();
    }

    /// <summary>Bindings with the column and mapping - one projection for the list and for a single record.</summary>
    private IQueryable<BindingProjection> Rows(IQueryable<CellSourceBinding> bindings)
        => from b in bindings
           join c in db.ColumnDefs.AsNoTracking() on b.ColumnDefId equals c.Id
           join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
           select new BindingProjection
           {
               Binding = b,
               ColumnCode = c.Code,
               ColumnOrdinal = c.Ordinal,
               MonthNumber = c.MonthNumber,
               SourceEntityId = m.SourceEntityId,
               SourceField = m.SourceField,
               FieldMapIsActive = m.IsActive,
           };

    private sealed class BindingProjection
    {
        public CellSourceBinding Binding { get; init; } = null!;

        public string ColumnCode { get; init; } = null!;

        public int ColumnOrdinal { get; init; }

        public byte? MonthNumber { get; init; }

        public int SourceEntityId { get; init; }

        public string SourceField { get; init; } = null!;

        public bool FieldMapIsActive { get; init; }
    }
}
