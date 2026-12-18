// src/Ecr.Infrastructure/Persistence/CellSourceBindingStore.cs
using Ecr.Application.Ports;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-603: реалізація <see cref="ICellSourceBindingStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ Читання — без відстеження й одним запитом (прив'язки таблиці з колонкою й мапінгом — JOIN, не N+1); фільтр
/// <c>IsActive = 1</c> і <c>TableDefId</c> бере фільтрований <c>IX_CellSourceBinding_Table</c>.
/// </remarks>
public sealed class CellSourceBindingStore(EcrDbContext db) : ICellSourceBindingStore
{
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
            // ⛔ Перевірка обробника (TakenColumnsAsync) читає без блокування: дві одночасні прив'язки тієї самої комірки
            // проходять її обидві, другу відбиває індекс — та сама відмова, що й у перевірки, а не голий 500.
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
    }

    /// <inheritdoc />
    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    /// <inheritdoc />
    public async Task<string?> ProjectTimeZoneOfTableAsync(int tableDefId, CancellationToken ct)
    {
        // Ті самі шляхи «таблиця → аркуш → версія → проєкт», що й у ColumnProjectGrants (основний і приєднаний шаблон).
        var byTemplate =
            from t in db.TableDefs.AsNoTracking()
            where t.Id == tableDefId
            join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
            join p in db.Projects.AsNoTracking() on s.TemplateVersionId equals p.TemplateVersionId
            select new { p.Id, p.TimeZoneId };

        var byAttached =
            from t in db.TableDefs.AsNoTracking()
            where t.Id == tableDefId
            join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
            join pt in db.ProjectTemplates.AsNoTracking() on s.TemplateVersionId equals pt.CurrentTemplateVersionId
            join p in db.Projects.AsNoTracking() on pt.ProjectId equals p.Id
            select new { p.Id, p.TimeZoneId };

        var first = await byTemplate.Union(byAttached)
            .OrderBy(p => p.Id)
            .Select(p => p.TimeZoneId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return first;
    }

    /// <inheritdoc />
    public Task<bool> TemplateRowExistsAsync(int tableDefId, string rowKey, CancellationToken ct)
        => db.RowDefs.AsNoTracking()
            .AnyAsync(r => r.TableDefId == tableDefId && r.RowKeyValue == rowKey && !r.IsDeleted, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Zone, ProjectStatus Status)>> ProjectZonesAsync(CancellationToken ct)
    {
        var rows = await db.Projects.AsNoTracking()
            .Select(p => new { p.TimeZoneId, p.Status })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Select(r => (r.TimeZoneId, r.Status)).ToList();
    }

    /// <summary>Прив'язки з колонкою й мапінгом — одна проєкція для переліку й одного запису.</summary>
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
