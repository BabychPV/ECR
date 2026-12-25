using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IPermitHistoryStore"/> over <see cref="EcrDbContext"/>.</summary>
/// <param name="db">Database context.</param>
public sealed class PermitHistoryStore(EcrDbContext db) : IPermitHistoryStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<PermitSegmentRecord>> ListAsync(long documentId, CancellationToken ct)
        => await (from s in db.PermitSegments.AsNoTracking()
                  where s.DocumentId == documentId
                  join u in db.Users.AsNoTracking() on s.CreatedByUserId equals u.Id into users
                  from u in users.DefaultIfEmpty()
                  orderby s.ValidFrom, s.Id
                  select new PermitSegmentRecord(s, u == null ? null : u.DisplayName))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PermitSegment>> RowSegmentsAsync(
        long documentId, int tableDefId, long? sheetCopyId, string rowKey, int columnDefId, CancellationToken ct)
        => await db.PermitSegments
            .Where(s => s.DocumentId == documentId && s.TableDefId == tableDefId && s.SheetCopyId == sheetCopyId
                        && s.RowKey == rowKey && s.ColumnDefId == columnDefId)
            .OrderBy(s => s.ValidFrom)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PermitSegment>> HeaderSegmentsAsync(long documentId, int headerFieldDefId, CancellationToken ct)
        => await db.PermitSegments
            .Where(s => s.DocumentId == documentId && s.HeaderFieldDefId == headerFieldDefId)
            .OrderBy(s => s.ValidFrom)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// Дві гілки замість <c>SheetCopyId = @p OR …</c> — щоб діапазонне блокування сіло на seek фільтрованого
    /// <c>UQ_PermitSegment_Row</c>.
    /// </remarks>
    public async Task<IReadOnlyList<PermitSegment>> LockRowSegmentsAsync(
        long documentId, int tableDefId, long? sheetCopyId, string rowKey, int columnDefId, CancellationToken ct)
        => await (sheetCopyId is { } copy
                ? db.PermitSegments.FromSql($"""
                    SELECT * FROM doc.PermitSegment WITH (UPDLOCK, HOLDLOCK)
                     WHERE DocumentId = {documentId} AND TableDefId = {tableDefId} AND SheetCopyId = {copy}
                       AND RowKey = {rowKey} AND ColumnDefId = {columnDefId}
                    """)
                : db.PermitSegments.FromSql($"""
                    SELECT * FROM doc.PermitSegment WITH (UPDLOCK, HOLDLOCK)
                     WHERE DocumentId = {documentId} AND TableDefId = {tableDefId} AND SheetCopyId IS NULL
                       AND RowKey = {rowKey} AND ColumnDefId = {columnDefId}
                    """))
            .OrderBy(s => s.ValidFrom)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PermitSegment>> LockHeaderSegmentsAsync(long documentId, int headerFieldDefId, CancellationToken ct)
        => await db.PermitSegments.FromSql($"""
                SELECT * FROM doc.PermitSegment WITH (UPDLOCK, HOLDLOCK)
                 WHERE DocumentId = {documentId} AND HeaderFieldDefId = {headerFieldDefId}
                """)
            .OrderBy(s => s.ValidFrom)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellPermitPart>> PartsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        if (periodKeys.Count == 0)
        {
            return [];
        }

        return await db.CellPermitParts.AsNoTracking()
            .Where(p => periodKeys.Contains(p.PeriodKeyValue) && p.DocumentId == documentId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The parts of a month have the ids of its own template version: opened in a month after a move, the row has the parts of the months
    /// before it as well. The other ids of the table are asked for only when the row has parts under them.
    /// </remarks>
    public async Task<bool> RowHasPartsOfAsync(
        long documentId, int tableDefId, long? sheetCopyId, string rowKey, long registryEntryId, CancellationToken ct)
    {
        var tables = await db.CellPermitParts.AsNoTracking()
            .Where(p => p.DocumentId == documentId && p.SheetCopyId == sheetCopyId && p.RowKey == rowKey && p.RegistryEntryId == registryEntryId)
            .Select(p => p.TableDefId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        return tables.Count > 0
               && (tables.Contains(tableDefId)
                   || (await PermitHistoryUsage.VersionsOfTableAsync(db, tableDefId, ct).ConfigureAwait(false)).Intersect(tables).Any());
    }

    /// <inheritdoc />
    public void Add(PermitSegment segment) => db.PermitSegments.Add(segment);

    /// <inheritdoc />
    public void Remove(PermitSegment segment) => db.PermitSegments.Remove(segment);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellPermitPart>> LockCellPartsAsync(
        long documentId, int tableDefId, long? sheetCopyId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<string> rowKeys,
        IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
        => await db.CellPermitParts
            .FromSql($"SELECT * FROM doc.CellPermitPart WITH (UPDLOCK)")
            .Where(p => periodKeys.Contains(p.PeriodKeyValue) && p.DocumentId == documentId && p.TableDefId == tableDefId
                        && p.SheetCopyId == sheetCopyId && rowKeys.Contains(p.RowKey) && columnDefIds.Contains(p.ColumnDefId))
            .OrderBy(p => p.RowKey).ThenBy(p => p.ColumnDefId).ThenBy(p => p.PartNo)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void AddPart(CellPermitPart part) => db.CellPermitParts.Add(part);

    /// <inheritdoc />
    public void RemovePart(CellPermitPart part) => db.CellPermitParts.Remove(part);
}
