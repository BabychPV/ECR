// src/Ecr.Infrastructure/Persistence/PermitBindingService.Months.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-permit-rows-year-locks: a sheet kept once a year shows its rows in every month, so rows of a permit take the locks of all months
/// that could be approved meanwhile, before they get their numbers.
/// </summary>
/// <remarks>
/// An approval marks the rows it takes in by the number it draws under its lock (<see cref="LateRowRule"/>). Rows numbered before it
/// and committed after it would count as approved, though the approver never saw them.
/// </remarks>
public sealed partial class PermitBindingService
{
    /// <inheritdoc />
    public async Task<bool> EnterMonthsAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        var months = await MonthsToEnterAsync(documentId, periodKey, tableDefIds, ct).ConfigureAwait(false);
        if (months.Count == 0)
        {
            return false;
        }

        await sheetGate.EnterSheetsAsync(documentId, months, ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SheetPeriod>> MonthsToEnterAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        if (tableDefIds.Count == 0 || !await bindings.AnyActiveRowsAsync(tableDefIds, ct).ConfigureAwait(false))
        {
            return [];
        }

        var tables = await db.TableDefs
            .AsNoTracking()
            .Where(t => tableDefIds.Contains(t.Id))
            .Select(t => new { Table = t, Bound = db.PermitSheetBindings.Any(b => b.SheetTableDefId == t.Id && b.IsActive) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // The month itself: every sheet of the new tables, so that the locks the caller takes later are held already.
        var locks = tables.Select(t => new SheetPeriod(t.Table.SheetDefId, null, periodKey.Value)).ToHashSet();
        var ofTheYear = monthRouter is { Enabled: true }
                        && await monthRouter.GetDocumentAsync(documentId, periodKey, ct).ConfigureAwait(false) is not null
            ? tables.Where(t => t.Bound && monthRouter.AppliesToTable(t.Table)).Select(t => t.Table).ToList()
            : [];
        if (ofTheYear.Count > 0)
        {
            var months = (await ApprovableMonths.LoadAsync(db, clock.UtcNow, [documentId], ct).ConfigureAwait(false))
                .GetValueOrDefault((documentId, periodKey.Year), ApprovableMonths.None).CouldBeApproved;
            var own = ofTheYear.Select(t => t.SheetDefId).ToHashSet();
            var sheets = own.Select(s => (SheetDefId: s, CopyId: (long?)null))
                .Concat(await ReadersAsync(documentId, [.. ofTheYear.Select(t => t.Id)], own, ct).ConfigureAwait(false));
            locks.UnionWith(sheets.SelectMany(s => months.Select(m => new SheetPeriod(s.SheetDefId, s.CopyId, m))));
        }

        return [.. locks.OrderBy(l => l.SheetDefId).ThenBy(l => l.SheetCopyId ?? 0).ThenBy(l => l.PeriodKey)];
    }

    /// <summary>Other sheets whose formulas read the tables, with the copies of them the document has: they show the new rows too.</summary>
    private async Task<List<(int SheetDefId, long? CopyId)>> ReadersAsync(
        long documentId, List<int> tableDefIds, HashSet<int> own, CancellationToken ct)
    {
        var readers = (await (
                    from dependency in db.FormulaDependencies.AsNoTracking()
                    join formula in db.FormulaDefs.AsNoTracking() on dependency.FormulaDefId equals formula.Id
                    join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                    where dependency.TableDefId != null && tableDefIds.Contains(dependency.TableDefId.Value) && !formula.IsDeleted
                    select table.SheetDefId)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(s => !own.Contains(s))
            .ToList();
        if (readers.Count == 0)
        {
            return [];
        }

        // B14: after a move from a later year the document names the sheets of the new version; the code tells the copy there (MonthColumnReads.CopiedSheets).
        var copies = await (
                from copy in db.DocumentSheets.AsNoTracking()
                where copy.DocumentId == documentId && copy.CopyOfId != null && copy.IsIncluded
                join named in db.SheetDefs.AsNoTracking() on copy.SheetDefId equals named.Id
                join sheet in db.SheetDefs.AsNoTracking() on named.Code equals sheet.Code
                where readers.Contains(sheet.Id)
                select new { SheetDefId = sheet.Id, copy.Id })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. readers.Select(r => (r, (long?)null)).Concat(copies.Select(c => (c.SheetDefId, (long?)c.Id)))];
    }
}
