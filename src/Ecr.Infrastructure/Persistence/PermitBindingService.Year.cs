// src/Ecr.Infrastructure/Persistence/PermitBindingService.Year.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Permits.Validity;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-permit-row-limit: a row that the permit gets later in the year. A year sheet keeps its rows, and the values its months share, in the
/// first month; the page of a later month shows them from there. So the row goes to the first month too, as with "Add row".
/// </summary>
/// <remarks>
/// An approved first month does not count the row (<see cref="Application.Security.LateRowRule"/>); the page of a year shows it, marked. The other open months take it over
/// from the first one when their page is opened, as they do with every row.
/// </remarks>
public sealed partial class PermitBindingService
{
    /// <summary>The rows of the month itself, and those deleted in the first one: they do not come back.</summary>
    private static List<ExistingRow> OfTheMonth(List<ExistingRow> known) => known.FindAll(r => !r.OfFirstMonth || r.IsDeleted);

    /// <summary>
    /// The month that keeps the values of a column: the month itself, or the first one of the year for a value that all months share.
    /// <c>null</c> - another month; its own opening or refresh writes it.
    /// </summary>
    private async Task<PeriodKey?> KeptInAsync(YearTable? year, ColumnDef column, PeriodKey periodKey, CancellationToken ct)
        => year is null || !await monthRouter!.HasForeignOwnerAsync(year.Document, year.Table, column, periodKey, ct).ConfigureAwait(false)
            ? periodKey
            : column.IsMonthColumn ? null : year.First;

    private async Task<bool> IsClosedAsync(long documentId, PeriodKey month, CancellationToken ct)
        => await periods.FindPeriodStateAsync(documentId, month.Value, ct).ConfigureAwait(false) == PeriodState.Closed;

    /// <summary>
    /// The table of the first month if it may get rows now; <c>null</c> - the month is closed, it is submitted and keeps the set of rows its
    /// approver sees, or it was never opened.
    /// </summary>
    private async Task<long?> FirstMonthForNewRowsAsync(long documentId, YearTable year, List<ExistingRow> known, CancellationToken ct)
    {
        var (first, sheet, table) = (year.First.Value, year.Table.SheetDefId, year.Table.Id);
        if (await IsClosedAsync(documentId, year.First, ct).ConfigureAwait(false)
            || await db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db)
                .AnyAsync(
                    a => a.DocumentId == documentId && a.SheetDefId == sheet && a.PeriodKey == first && a.SheetCopyId == null
                         && a.Status == DocumentStatus.Submitted,
                    ct)
                .ConfigureAwait(false))
        {
            return null;
        }

        return known.Find(r => r.OfFirstMonth)?.InstanceId
               ?? await db.TableInstances.AsNoTracking().OriginalOnly()
                   .Where(i => i.PeriodKeyValue == first && i.DocumentId == documentId && i.TableDefId == table)
                   .Select(i => (long?)i.Id)
                   .FirstOrDefaultAsync(ct)
                   .ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the rows of the plan to the month and to the first month of the year, whichever does not have them; returns how many. A value goes to
    /// the month that keeps its column.
    /// </summary>
    /// <remarks>
    /// The number of commands does not depend on the number of rows. If the first month can't take them, the month gets its rows as
    /// before, with a warning that their shared values do not show.
    /// </remarks>
    private async Task<int> InsertRowsOfYearAsync(
        long documentId,
        PeriodKey periodKey,
        long instanceId,
        PermitBindingView view,
        PermitRowPlan plan,
        List<ExistingRow> known,
        YearTable year,
        List<PermitBindingIssue> warnings,
        List<PermitChangedCell> changed,
        CancellationToken ct,
        int author = SystemUserId)
    {
        var deleted = known.Where(r => r.IsDeleted).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var own = known.Where(r => !r.OfFirstMonth && !r.IsDeleted).ToDictionary(r => r.Key, r => r.Ordinal, StringComparer.Ordinal);
        var first = known.Where(r => r.OfFirstMonth && !r.IsDeleted).ToDictionary(r => r.Key, r => r.Ordinal, StringComparer.Ordinal);
        var rows = plan.Rows.Where(p => !deleted.Contains(p.RowKey) && !(own.ContainsKey(p.RowKey) && first.ContainsKey(p.RowKey))).ToList();
        var fresh = rows.FindAll(p => !first.ContainsKey(p.RowKey));
        if (rows.Count == 0)
        {
            return 0;
        }

        var firstInstanceId = fresh.Count == 0 ? null : await FirstMonthForNewRowsAsync(documentId, year, known, ct).ConfigureAwait(false);
        if (fresh.Count > 0 && firstInstanceId is null)
        {
            warnings.Add(FirstMonthHeld(fresh.Count, year.First, await PeriodKindAsync(documentId, ct).ConfigureAwait(false)));
            return await InsertRowsAsync(
                    documentId, periodKey, instanceId, view, plan, OfTheMonth(known), warnings, changed, ct, author)
                .ConfigureAwait(false);
        }

        if (fresh.Count > 0)
        {
            fresh = await WithinLimitAsync(year.Table.Id, fresh, known.Count(r => r.OfFirstMonth), warnings, ct).ConfigureAwait(false);
            var taken = fresh.Select(p => p.RowKey).ToHashSet(StringComparer.Ordinal);
            rows = rows.FindAll(p => first.ContainsKey(p.RowKey) || taken.Contains(p.RowKey));
        }

        var last = known.Count == 0 ? 0 : known.Max(r => r.Ordinal);
        var ordinals = rows.ToDictionary(
            p => p.RowKey,
            p => first.TryGetValue(p.RowKey, out var there) || own.TryGetValue(p.RowKey, out there) ? there : ++last,
            StringComparer.Ordinal);
        var now = clock.UtcNow;
        var added = new List<RowChangeRecord>();
        var ids = new Dictionary<(PeriodKey Period, string RowKey), long>();
        void Added(PeriodKey period, long tableInstanceId, long rowId, string rowKey)
        {
            ids[(period, rowKey)] = rowId;
            added.Add(new RowChangeRecord(
                now, documentId, period.Value, tableInstanceId, year.Table.Id, rowId, rowKey, RowChangeAction.Added,
                author, CellChangeOrigins.Permit, CorrelationId: null));
        }

        if (fresh.Count > 0)
        {
            foreach (var row in await AddAbsentAsync(year.First, firstInstanceId!.Value, fresh.Select(p => (p.RowKey, ordinals[p.RowKey])), now, ct)
                         .ConfigureAwait(false))
            {
                Added(year.First, firstInstanceId.Value, row.Id, row.RowKey);
            }
        }

        var missing = rows.FindAll(p => !own.ContainsKey(p.RowKey));
        if (missing.Count > 0)
        {
            var firstId = await bulk.ReserveIdsAsync("doc.TableRowSeq", missing.Count, ct).ConfigureAwait(false);
            for (var i = 0; i < missing.Count; i++)
            {
                var key = missing[i].RowKey;
                db.TableRows.Add(new TableRow(periodKey, firstId + i, instanceId, RowKey.Create(key), ordinals[key], now));
                Added(periodKey, instanceId, firstId + i, key);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        if (added.Count == 0)
        {
            return 0;
        }

        await rowAudit.WriteRowChangesAsync(added, ct).ConfigureAwait(false);

        var columns = new Dictionary<string, (ColumnDef Column, PeriodKey KeptIn)>(StringComparer.Ordinal);
        foreach (var column in await db.ColumnDefs.AsNoTracking()
                     .Where(c => c.TableDefId == year.Table.Id && !c.IsDeleted)
                     .ToListAsync(ct).ConfigureAwait(false))
        {
            if (await KeptInAsync(year, column, periodKey, ct).ConfigureAwait(false) is { } keptIn)
            {
                columns[column.Code] = (column, keptIn);
            }
        }

        var upserts = new List<CellRecord>();
        var audits = new List<CellChangeRecord>();
        foreach (var planned in rows)
        {
            foreach (var (code, value) in planned.Cells)
            {
                if (value is null || !columns.TryGetValue(code, out var place)
                    || !ids.TryGetValue((place.KeptIn, planned.RowKey), out var rowId))
                {
                    continue;
                }

                if (ToCellValue(place.Column.DataType, value) is not { } data)
                {
                    warnings.Add(Warning(
                        "binding.warning.valueSkipped",
                        $"The value of column '{code}' of row {planned.RowKey} was not written: type {place.Column.DataType} is not supported."));
                    continue;
                }

                var address = new CellAddress(place.KeptIn, rowId, place.Column.Id);
                upserts.Add(new CellRecord(address, year.Table.Id, data));
                changed.Add(new PermitChangedCell(
                    rowId, place.Column.Id, place.KeptIn.Value, place.KeptIn == periodKey ? instanceId : firstInstanceId!.Value));
                audits.Add(new CellChangeRecord(
                    now, address, documentId, planned.RowKey, OldValue: null, NewValue: Describe(data),
                    author, CellChangeOrigins.Permit, IsLateEdit: false, CorrelationId: null));
            }
        }

        if (upserts.Count > 0)
        {
            await WriteCellsAsync(
                    upserts.GroupBy(u => u.Address.PeriodKey).OrderBy(g => g.Key.Value).Select(g => new CellChangeSet(
                        g.Key == periodKey ? instanceId : firstInstanceId!.Value, [.. g], Deletes: [], TouchedRowIds: [], author,
                        IsLateEdit: false)),
                    audits, ct)
                .ConfigureAwait(false);
        }

        return ids.Keys.Select(k => k.RowKey).Distinct(StringComparer.Ordinal).Count();
    }

    /// <summary>
    /// Adds the rows that the table of the month does not have and returns them. Two months that open at the same time hold shared locks and bring
    /// the same row: the second waits for the first one here and then finds the row.
    /// </summary>
    private async Task<List<AddedRow>> AddAbsentAsync(
        PeriodKey month, long instanceId, IEnumerable<(string RowKey, int Ordinal)> rows, DateTime at, CancellationToken ct)
    {
        var wanted = JsonSerializer.Serialize(rows.Select(r => new { K = r.RowKey, O = r.Ordinal }));
        return await db.Database.SqlQuery<AddedRow>(
                $"""
                SET NOCOUNT ON;
                DECLARE @added TABLE (Id bigint NOT NULL PRIMARY KEY, RowKey nvarchar(100) NOT NULL);

                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                OUTPUT inserted.Id, inserted.RowKey INTO @added (Id, RowKey)
                SELECT {month.Value}, NEXT VALUE FOR doc.TableRowSeq, {instanceId}, n.K, NULL, n.O, 0, 0, {at}
                FROM   OPENJSON({wanted}) WITH (K nvarchar(100), O int) AS n
                WHERE  NOT EXISTS (SELECT 1 FROM doc.TableRow r WITH (UPDLOCK, HOLDLOCK)
                                   WHERE r.PeriodKey = {month.Value} AND r.TableInstanceId = {instanceId} AND r.RowKey = n.K);

                SELECT Id, RowKey FROM @added;
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    private sealed class AddedRow
    {
        public long Id { get; set; }

        public string RowKey { get; set; } = string.Empty;
    }

    /// <summary>Kind of the periods of the project, which names them; read only for a warning.</summary>
    private Task<Domain.Enums.PeriodKind> PeriodKindAsync(long documentId, CancellationToken ct)
        => db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Join(db.Projects.AsNoTracking(), d => d.ProjectId, p => p.Id, (_, p) => p.PeriodKind)
            .FirstOrDefaultAsync(ct);

    private static PermitBindingIssue FirstMonthHeld(int count, PeriodKey first, Domain.Enums.PeriodKind kind)
    {
        var month = PermitMonthCoverage.DescribePeriods([first.Value], kind);
        return new PermitBindingIssue(
            "binding.warning.firstMonthHeld",
            new Dictionary<string, string>
            {
                ["count"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["month"] = month,
            },
            $"The shared values of {count} rows, such as the limit, were not updated: they are kept in {month}, which is closed, submitted or not opened yet.");
    }
}
