using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IDocumentVersionStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class DocumentVersionStore(
    EcrDbContext db, ICellStore? cellStore = null, IMonthColumnRouter? router = null, ArchiveAwareCellReader? archive = null) : IDocumentVersionStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<DocumentVersionRecord>> ListAsync(
        long documentId, PeriodKey periodKey, int max, CancellationToken ct)
        => await (
            from s in db.SubmissionSnapshots.AsNoTracking()
            where s.DocumentId == documentId && s.PeriodKey == periodKey.Value
            join u in db.Users.AsNoTracking() on s.SubmittedByUserId equals u.Id into users
            from u in users.DefaultIfEmpty()
            orderby s.SubmittedAt descending, s.Id descending
            select new DocumentVersionRecord(
                s.Id, s.SheetDefId, s.PeriodKey, s.SubmittedAt, s.SubmittedByUserId,
                u == null ? null : u.DisplayName, s.TemplateVersionId))
            .Take(max)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<DocumentVersionPayload?> FindAsync(long documentId, long versionId, CancellationToken ct)
        => await db.SubmissionSnapshots.AsNoTracking()
            .Where(s => s.Id == versionId && s.DocumentId == documentId)
            .Select(s => new DocumentVersionPayload(s.Id, s.PeriodKey, s.PayloadJson, s.SheetDefId, s.TemplateVersionId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubmissionPayloadCell>> ReadCurrentAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        var p = periodKey.Value;

        // ⛔ Q-17.fix (B3): зріз подання читає МАРШРУТИЗОВАНИЙ ICellStore (значення власників), тож і «поточний стан»
        // у порівнянні мусить іти тим самим читачем — інакше кожна колонка з чужим власником виходить «зміною».
        // Прапор вимкнено → нижче лишається прямий запит, як було.
        // ✎ D-474: маршрутизація — властивість версії шаблону документа, тож питаємо про ДОКУМЕНТ.
        if (router is { Enabled: true } && cellStore is not null
            // ✎ B2 (A-2): маршрутизація — за версією ПЕРІОДУ порівняння (після переносу «з місяця» вона може відрізнятися).
            && await router.GetDocumentAsync(documentId, periodKey, ct).ConfigureAwait(false) is not null)
        {
            var instanceIds = archive is not null && await ArchivedDocumentMonth.HoldsAsync(db, documentId, p, ct).ConfigureAwait(false)
                ? await ArchivedInstanceIdsAsync(archive, documentId, periodKey, ct).ConfigureAwait(false)
                : await db.TableInstances.AsNoTracking()
                    .Where(i => i.DocumentId == documentId && i.PeriodKeyValue == p)
                    .Select(i => i.Id)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            if (instanceIds.Count == 0)
            {
                return [];
            }

            var slices = await cellStore.ReadSlicesAsync(instanceIds, periodKey, ct).ConfigureAwait(false);
            // R4: a row added after the approval is no change of what was approved.
            var late = (await LateRowReader
                    .OfInstancesAsync(db, router, instanceIds, periodKey, Application.Security.LateRowsOf.Month, ct).ConfigureAwait(false))
                .Select(r => r.RowId)
                .ToHashSet();
            var lateColumns = await LateColumnsAsync(instanceIds, periodKey, ct).ConfigureAwait(false);
            return SubmissionPayload.Read(SubmissionPayload.Write(
                slices.SelectMany(s => s.Value.Where(c => !lateColumns.Contains((s.Key, c.Address.ColumnDefId))))
                    .Where(c => c.Address.PeriodKey.Value == p && !late.Contains(c.Address.TableRowId))));
        }

        // A year in the archive has no live tables, or - while it is being given back - only a part of them: without this the values looked
        // removed since the submission.
        if (cellStore is not null && archive is not null && await ArchivedDocumentMonth.HoldsAsync(db, documentId, p, ct).ConfigureAwait(false))
        {
            var archived = await ArchivedInstanceIdsAsync(archive, documentId, periodKey, ct).ConfigureAwait(false);
            var slices = await cellStore.ReadSlicesAsync(archived, periodKey, ct).ConfigureAwait(false);
            var lateArchived = await LateColumnsAsync(archived, periodKey, ct).ConfigureAwait(false);
            return SubmissionPayload.Read(SubmissionPayload.Write(
                slices.SelectMany(s => s.Value.Where(c => !lateArchived.Contains((s.Key, c.Address.ColumnDefId))))
                    .Where(c => c.Address.PeriodKey.Value == p)));
        }

        var cells = await (
            from instance in db.TableInstances.AsNoTracking()
            where instance.DocumentId == documentId && instance.PeriodKeyValue == p
            join row in db.TableRows.AsNoTracking()
                on new { P = instance.PeriodKeyValue, I = instance.Id }
                equals new { P = row.PeriodKeyValue, I = row.TableInstanceId }
            join cell in db.CellValues.AsNoTracking()
                on new { P = row.PeriodKeyValue, R = row.Id }
                equals new { P = cell.PeriodKeyValue, R = cell.TableRowId }
            where !row.IsDeleted
            select new CellRow(
                instance.Id, cell.TableRowId, cell.ColumnDefId, cell.TableDefId, cell.ValueNumeric, cell.ValueString,
                cell.ValueDate, cell.ValueBool, cell.ValueRegistryEntryId, cell.ValueUnitId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var lateLive = await LateColumnsAsync([.. cells.Select(c => c.TableInstanceId).Distinct()], periodKey, ct).ConfigureAwait(false);

        // Той самий запис, що й у зрізі (SubmitSheetHandler): обидві сторони порівняння — одна форма.
        return SubmissionPayload.Read(SubmissionPayload.Write(cells.Where(c => !lateLive.Contains((c.TableInstanceId, c.ColumnDefId))).Select(c => new CellRecord(
            new CellAddress(periodKey, c.RowId, c.ColumnDefId),
            c.TableDefId,
            new CellValueData
            {
                ValueNumeric = c.Numeric,
                ValueString = c.Text,
                ValueDate = c.Date,
                ValueBool = c.Bool,
                ValueRegistryEntryId = c.RegistryEntryId,
                ValueUnitId = c.UnitId,
            }))));
    }

    /// <summary>A column the template got after the approval is no change of what was approved either.</summary>
    private async Task<HashSet<(long TableInstanceId, int ColumnDefId)>> LateColumnsAsync(
        IReadOnlyCollection<long> instanceIds, PeriodKey periodKey, CancellationToken ct)
        => [.. (await LateColumnReader
                .OfInstancesAsync(db, instanceIds, periodKey, Application.Security.LateRowsOf.Month, ct).ConfigureAwait(false))
            .Select(c => (c.TableInstanceId, c.ColumnDefId))];

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, RowLabel>> DescribeRowsAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct)
    {
        if (rowIds.Count == 0)
        {
            return new Dictionary<long, RowLabel>();
        }

        var p = periodKey.Value;
        var ids = rowIds.ToList();
        var rows = await (
            from row in db.TableRows.AsNoTracking()
            join instance in db.TableInstances.AsNoTracking()
                on new { P = row.PeriodKeyValue, I = row.TableInstanceId }
                equals new { P = instance.PeriodKeyValue, I = instance.Id }
            join table in db.TableDefs.AsNoTracking() on instance.TableDefId equals table.Id
            where row.PeriodKeyValue == p && ids.Contains(row.Id)
            select new LabelRow(row.Id, table.Code, row.RowKeyValue))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // A year in the archive, or one of which only some rows are given back so far.
        if (rows.Count < ids.Count && archive is not null)
        {
            var live = rows.Select(r => r.RowId).ToHashSet();
            rows.AddRange(await archive
                .DescribeArchivedRowsAsync(documentId, periodKey, [.. ids.Where(id => !live.Contains(id))], ct).ConfigureAwait(false));
        }

        return rows.ToDictionary(r => r.RowId, r => new RowLabel(r.TableCode, r.RowKey));
    }

    /// <summary>The table instances of a document month that lies in the archive.</summary>
    private static async Task<List<long>> ArchivedInstanceIdsAsync(
        ArchiveAwareCellReader archive, long documentId, PeriodKey periodKey, CancellationToken ct)
        => [.. (await archive.ReadArchivedTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false)).Select(i => i.TableInstanceId)];

    private sealed record CellRow(
        long TableInstanceId, long RowId, int ColumnDefId, int TableDefId, decimal? Numeric, string? Text,
        DateTime? Date, bool? Bool, long? RegistryEntryId, int? UnitId);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, string>> ColumnCodesAsync(
        IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
    {
        var ids = columnDefIds.ToList();
        return ids.Count == 0
            ? new Dictionary<int, string>()
            : await db.ColumnDefs.AsNoTracking()
                .Where(c => ids.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Code, ct)
                .ConfigureAwait(false);
    }
}
