// src/Ecr.Infrastructure/Persistence/WaitingIssueReader.cs
using System.Globalization;
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IWaitingIssueReader"/> over <c>ext.WaitingCellValue</c>.</summary>
public sealed class WaitingIssueReader(EcrDbContext db, IMonthColumnRouter? monthRouter = null) : IWaitingIssueReader
{
    /// <inheritdoc />
    public async Task<WaitingIssueFacts> ReadAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, string language, CancellationToken ct)
    {
        var shared = YearSharedTables.Of(db, monthRouter?.AllVersions == true);
        var rows = await (
                from w in db.WaitingCellValues.AsNoTracking()
                where w.DocumentId == documentId && periodKeys.Contains(w.PeriodKey)
                join i in db.TableInstances.AsNoTracking()
                    on new { Id = w.TableInstanceId, w.PeriodKey } equals new { i.Id, PeriodKey = i.PeriodKeyValue }
                join t in db.TableDefs.AsNoTracking() on w.TableDefId equals t.Id
                join sheet in db.SheetDefs.AsNoTracking() on t.SheetDefId equals sheet.Id
                join c in db.ColumnDefs.AsNoTracking() on w.ColumnDefId equals c.Id
                // As in the document list (DocumentIssueCounts): a sheet excluded from the document asks nobody. By its code: a later version
                // of the template has a sheet of its own.
                where !db.DocumentSheets.Any(
                    s => s.DocumentId == w.DocumentId && !s.IsIncluded
                         && (i.SheetCopyId == null ? s.CopyOfId == null : s.Id == i.SheetCopyId)
                         && db.SheetDefs.Any(d => d.Id == s.SheetDefId && d.Code == sheet.Code))
                from r in db.TableRows.AsNoTracking()
                    .Where(x => x.PeriodKeyValue == w.PeriodKey && x.TableInstanceId == w.TableInstanceId && x.RowKeyValue == w.RowKey
                                && !x.IsDeleted)
                    .DefaultIfEmpty()
                from v in db.CellValues.AsNoTracking()
                    .Where(x => r != null && x.PeriodKeyValue == w.PeriodKey && x.TableRowId == r.Id && x.ColumnDefId == w.ColumnDefId
                                && !x.IsEmpty)
                    .DefaultIfEmpty()
                join e in db.SourceEntities.AsNoTracking() on w.SourceEntityId equals (int?)e.Id into entities
                from source in entities.DefaultIfEmpty()
                join u in db.Users.AsNoTracking() on w.LeftByUserId equals (int?)u.Id into users
                from user in users.DefaultIfEmpty()
                select new
                {
                    Value = w,
                    t.SheetDefId,
                    i.SheetCopyId,
                    TableCode = t.Code,
                    ColumnCode = c.Code,
                    c.DataType,
                    c.Scale,
                    Shared = !c.IsMonthColumn && shared.Any(s => s.Id == w.TableDefId),
                    RowExists = r != null,
                    Number = v == null ? null : v.ValueNumeric,
                    Text = v == null ? null : v.ValueString,
                    Date = v == null ? null : v.ValueDate,
                    Flag = v == null ? null : v.ValueBool,
                    Entry = v == null ? null : v.ValueRegistryEntryId,
                    SourceName = source == null ? null : source.DisplayName ?? source.Code,
                    LeftBy = user == null ? null : user.DisplayName,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return WaitingIssueFacts.None;
        }

        // The number of a registry entry says nothing to a person: its name.
        var entryIds = rows
            .Where(r => r.DataType == CellDataType.Lookup)
            .SelectMany(r => new[] { r.Entry, EntryOf(r.Value.Value) })
            .OfType<long>()
            .Distinct()
            .ToList();
        var entries = new Dictionary<long, string>();
        if (entryIds.Count > 0)
        {
            var found = await db.RegistryEntries
                .AsNoTracking()
                .Where(e => entryIds.Contains(e.Id))
                .Select(e => new { e.Id, e.Code, e.DisplayL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var entry in found)
            {
                entries[entry.Id] = entry.DisplayL10n.Get(language) is { Length: > 0 } name ? name : entry.Code;
            }
        }

        string? NameOf(long? id) => id is { } known ? entries.GetValueOrDefault(known) : null;

        var states = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(a => a.DocumentId == documentId)
            .Select(a => new { a.SheetDefId, a.SheetCopyId, a.PeriodKey, a.Status, a.ApprovedAt, a.ReopenedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new WaitingIssueFacts(
            [
                .. rows.Select(r => new WaitingIssueRow(
                    r.Value,
                    r.SheetDefId,
                    r.SheetCopyId,
                    r.TableCode,
                    r.ColumnCode,
                    r.DataType,
                    r.Scale,
                    r.Shared,
                    r.RowExists,
                    r.DataType == CellDataType.Lookup
                        ? NameOf(r.Entry)
                        : WaitingValueText.Of(r.Number ?? (object?)r.Date ?? (object?)r.Flag ?? r.Text),
                    WaitingValueText.Of(r.Entry ?? (object?)r.Number ?? (object?)r.Date ?? (object?)r.Flag ?? r.Text),
                    r.DataType == CellDataType.Lookup ? NameOf(EntryOf(r.Value.Value)) ?? r.Value.Value : r.Value.Value,
                    r.SourceName,
                    r.LeftBy)),
            ],
            states.ToDictionary(a => (a.SheetDefId, a.SheetCopyId, a.PeriodKey), a => new WaitingSheetState(a.Status, a.ApprovedAt, a.ReopenedAt)));
    }

    private static long? EntryOf(string? text)
        => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}
