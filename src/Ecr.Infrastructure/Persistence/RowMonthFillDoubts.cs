using System.Globalization;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-month-rows-two-numbers: why a table with its months in rows may not become one table of the year (<see cref="RowMonthFill"/>). After the
/// change every month shows the numbers of the first month, so every copy there is must already show them: an approved month must not change by
/// itself, and an open one must not get an older number that nobody marks. When in doubt the table stays, and the nightly check names the reason.
/// </summary>
internal static class RowMonthFillDoubts
{
    /// <summary>The first reason found; <c>null</c> - nothing is lost and no month changes.</summary>
    /// <param name="db">Context; for the fill, in the transaction that holds the documents of the table.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>Typed values come first: they are what a person has to save before anything else is done with the table.</remarks>
    public static async Task<RowMonthDoubt?> FindAsync(EcrDbContext db, int tableDefId, CancellationToken ct)
    {
        if (await TypedOutsideFirstMonthAsync(db, tableDefId, ct).ConfigureAwait(false) is { Length: > 0 } typed)
        {
            return new("MONTHS_IN_ROWS_TYPED", $"values were typed into {typed}, not into the first month of the year", typed);
        }

        // Kept once, the table is calculated in the first month: a formula that asks for the opened month would answer for that one.
        if (await db.FormulaDefs.AnyAsync(f => f.TableDefId == tableDefId && !f.IsDeleted && f.Expression.Contains("[Period"), ct).ConfigureAwait(false))
        {
            return new("MONTHS_IN_ROWS_PERIOD_FORMULA", "a formula depends on the opened month");
        }

        // The results of a methodology belong to one month and one sheet: they have no row of the year to be protected by.
        if (await db.CalculationBindings.AnyAsync(b => b.IsActive && b.TableDefId == tableDefId, ct).ConfigureAwait(false))
        {
            return new("MONTHS_IN_ROWS_METHODOLOGY", "a methodology gives results in it");
        }

        if (await ManualNumbersAsync(db, tableDefId, ct).ConfigureAwait(false))
        {
            return new(
                "MONTHS_IN_ROWS_MANUAL",
                "a formula of a cell in a column people type into allows a manual number, which a table of the whole year does not take");
        }

        if (await ArchivedAsync(db, tableDefId, ct).ConfigureAwait(false) is { } archived)
        {
            var month = archived.ToString(CultureInfo.InvariantCulture);
            return new("MONTHS_IN_ROWS_ARCHIVED", $"month {month} is in the archive with a copy of its own", month);
        }

        if (await OtherNumbersAsync(db, tableDefId, ct).ConfigureAwait(false) is { } other)
        {
            var month = other.ToString(CultureInfo.InvariantCulture);
            return new("MONTHS_IN_ROWS_DIFFERS", $"{month} shows other numbers than the first month of its year", month);
        }

        return null;
    }

    /// <summary>
    /// A person may type a number in place of such a formula, or has done it. In one table of the year only a calculated column allows that
    /// (<c>PatchCellsHandler.RefuseRoutedInput</c>): the number could neither be typed nor taken back any more.
    /// </summary>
    private static async Task<bool> ManualNumbersAsync(EcrDbContext db, int tableDefId, CancellationToken ct)
    {
        var typed = db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == tableDefId && c.DataType != CellDataType.Formula && c.DataType != CellDataType.Calculated);
        return await typed
            .AnyAsync(
                c => db.FormulaDefs.Any(f => f.TableDefId == tableDefId && f.ColumnDefId == c.Id && f.Scope == FormulaScope.Cell
                                             && f.AllowManualOverride && !f.IsDeleted)
                     || db.Set<CellFormulaOverride>().Any(o => o.ColumnDefId == c.Id),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>The months, other than the first of their year, with a value a person typed; empty - none.</summary>
    /// <remarks>Month by month, so that each reading goes to one partition. A copy of the sheet keeps its months apart and does not count.</remarks>
    private static async Task<string> TypedOutsideFirstMonthAsync(EcrDbContext db, int tableDefId, CancellationToken ct)
    {
        var found = new List<string>();
        var periods = await db.TableInstances.AsNoTracking()
            .Where(i => i.TableDefId == tableDefId && i.SheetCopyId == null)
            .Select(i => i.PeriodKeyValue).Distinct().OrderBy(p => p).ToListAsync(ct).ConfigureAwait(false);
        foreach (var period in periods)
        {
            var typed = await (
                    from instance in db.TableInstances.AsNoTracking()
                    where instance.PeriodKeyValue == period && instance.TableDefId == tableDefId && instance.SheetCopyId == null
                    join document in db.Documents.AsNoTracking() on instance.DocumentId equals document.Id
                    where db.Periods.Any(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue / 100 == period / 100 && p.PeriodKeyValue < period)
                    join row in db.TableRows.AsNoTracking() on new { Period = instance.PeriodKeyValue, Instance = instance.Id }
                        equals new { Period = row.PeriodKeyValue, Instance = row.TableInstanceId }
                    where !row.IsDeleted
                    join cell in db.CellValues.AsNoTracking() on new { Period = row.PeriodKeyValue, Row = row.Id }
                        equals new { Period = cell.PeriodKeyValue, Row = cell.TableRowId }
                    where !cell.IsCalculated && !cell.IsEmpty
                    select cell.TableRowId)
                .AnyAsync(ct)
                .ConfigureAwait(false);
            if (typed)
            {
                found.Add(period.ToString(CultureInfo.InvariantCulture));
            }
        }

        return string.Join(", ", found);
    }

    private static async Task<int?> ArchivedAsync(EcrDbContext db, int tableDefId, CancellationToken ct)
        => (await db.Database
                .SqlQuery<int>($"SELECT TOP (1) i.PeriodKey AS Value FROM arc.TableInstance AS i WHERE i.TableDefId = {tableDefId} ORDER BY i.PeriodKey")
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(p => (int?)p).FirstOrDefault();

    /// <summary>
    /// A month whose copy of the table differs from the one of the first month in anything that is shown: a row, a value of any type, whether it
    /// is calculated or typed in place of a formula, a formula error. An open month counts like an approved one: when the first month is approved
    /// and an input changes, only the open copies are calculated again, and theirs are the newer numbers.
    /// </summary>
    /// <remarks>
    /// One command for all documents. A month without a copy is no difference while it and the first month are open: it was never opened. When one of
    /// them is submitted or approved it is: nothing says that the kept numbers of the first month are those of today. Old states of a version
    /// without approval count as well: a table too many stays as it is, never one too few.
    /// </remarks>
    private static async Task<int?> OtherNumbersAsync(EcrDbContext db, int tableDefId, CancellationToken ct)
        => (await db.Database
                .SqlQuery<int>(
                    $"""
                     WITH shown AS
                     (
                         SELECT i.DocumentId, i.PeriodKey, r.RowKey, c.ColumnDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                                c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, o.Reason
                           FROM doc.TableInstance AS i
                           JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
                           LEFT JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.IsEmpty = 0
                           LEFT JOIN doc.CellFormulaOverride AS o
                             ON o.PeriodKey = c.PeriodKey AND o.TableRowId = c.TableRowId AND o.ColumnDefId = c.ColumnDefId
                          WHERE i.TableDefId = {tableDefId} AND i.SheetCopyId IS NULL
                         UNION ALL
                         SELECT e.DocumentId, e.PeriodKey, e.RowKey, e.ColumnDefId, NULL, NULL, NULL, NULL, NULL, NULL, NULL, e.Kind + N':' + e.ErrorCode
                           FROM calc.FormulaError AS e
                          WHERE e.TableDefId = {tableDefId} AND e.SheetCopyId IS NULL
                     ),
                     held AS
                     (
                         SELECT x.DocumentId, p.PeriodKey, first.PeriodKey AS FirstKey
                           FROM (SELECT DISTINCT i.DocumentId FROM doc.TableInstance AS i WHERE i.TableDefId = {tableDefId} AND i.SheetCopyId IS NULL) AS x
                           JOIN doc.Document AS d ON d.Id = x.DocumentId
                           JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
                          CROSS APPLY (SELECT MIN(f.PeriodKey) AS PeriodKey FROM doc.Period AS f
                                        WHERE f.ProjectId = d.ProjectId AND f.PeriodKey / 100 = p.PeriodKey / 100) AS first
                          WHERE p.PeriodKey > first.PeriodKey
                            AND (EXISTS (SELECT 1 FROM doc.TableInstance AS i
                                          WHERE i.PeriodKey = p.PeriodKey AND i.DocumentId = x.DocumentId AND i.TableDefId = {tableDefId} AND i.SheetCopyId IS NULL)
                                 OR EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                                             JOIN cfg.TableDef AS t ON t.SheetDefId = a.SheetDefId AND t.Id = {tableDefId}
                                            WHERE a.DocumentId = x.DocumentId AND a.PeriodKey IN (p.PeriodKey, first.PeriodKey) AND a.SheetCopyId IS NULL
                                              AND a.Status IN ({(byte)DocumentStatus.Submitted}, {(byte)DocumentStatus.Approved})))
                     )
                     SELECT TOP (1) h.PeriodKey AS Value
                       FROM held AS h
                      WHERE EXISTS (SELECT s.RowKey, s.ColumnDefId, s.ValueString, s.ValueNumeric, s.ValueDate, s.ValueBool, s.ValueRegistryEntryId, s.ValueUnitId, s.IsCalculated, s.Reason FROM shown AS s WHERE s.DocumentId = h.DocumentId AND s.PeriodKey = h.PeriodKey
                                    EXCEPT
                                    SELECT s.RowKey, s.ColumnDefId, s.ValueString, s.ValueNumeric, s.ValueDate, s.ValueBool, s.ValueRegistryEntryId, s.ValueUnitId, s.IsCalculated, s.Reason FROM shown AS s WHERE s.DocumentId = h.DocumentId AND s.PeriodKey = h.FirstKey)
                         OR EXISTS (SELECT s.RowKey, s.ColumnDefId, s.ValueString, s.ValueNumeric, s.ValueDate, s.ValueBool, s.ValueRegistryEntryId, s.ValueUnitId, s.IsCalculated, s.Reason FROM shown AS s WHERE s.DocumentId = h.DocumentId AND s.PeriodKey = h.FirstKey
                                    EXCEPT
                                    SELECT s.RowKey, s.ColumnDefId, s.ValueString, s.ValueNumeric, s.ValueDate, s.ValueBool, s.ValueRegistryEntryId, s.ValueUnitId, s.IsCalculated, s.Reason FROM shown AS s WHERE s.DocumentId = h.DocumentId AND s.PeriodKey = h.PeriodKey)
                      ORDER BY h.PeriodKey
                     """)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(p => (int?)p).FirstOrDefault();
}

/// <summary>Why a table may not become one table of the year.</summary>
/// <param name="Finding">Code of the finding of the nightly check, with its own text and advice.</param>
/// <param name="Reason">For the log.</param>
/// <param name="Periods">The months it is about.</param>
internal sealed record RowMonthDoubt(string Finding, string Reason, string? Periods = null);
