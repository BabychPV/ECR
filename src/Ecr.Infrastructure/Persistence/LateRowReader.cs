// src/Ecr.Infrastructure/Persistence/LateRowReader.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>A row that is later than the approval of its month.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="RowId">Row.</param>
internal sealed record LateRow(long TableInstanceId, long RowId);

/// <summary><see cref="LateRowRule"/> for the rows of table instances, in one command.</summary>
/// <remarks>
/// Only the first month of the year can have such rows: it holds the rows of the whole year, any other approved month does not get
/// them. So the answer for another month is empty by the calendar, and the id of the row is the one the rule asks for.
/// </remarks>
internal static class LateRowReader
{
    /// <summary>The late rows of the instances. No command where no late row is possible.</summary>
    /// <param name="db">Context.</param>
    /// <param name="router">Month columns; <c>null</c> or off - every month has its own rows, and an approved month gets none.</param>
    /// <param name="tableInstanceIds">Table instances of the month.</param>
    /// <param name="periodKey">The month.</param>
    /// <param name="view">What the rows are read for.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<LateRow>> OfInstancesAsync(
        EcrDbContext db, IMonthColumnRouter? router, IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, LateRowsOf view,
        CancellationToken ct)
    {
        // Without the flag for all versions the only routed documents are the yearly ones, and their page shows every row.
        if (router is not { Enabled: true } || tableInstanceIds.Count == 0 || (view == LateRowsOf.Page && !router.AllVersions))
        {
            return [];
        }

        var period = periodKey.Value;
        var yearStart = periodKey.Year * 100;
        var ids = System.Text.Json.JsonSerializer.Serialize(tableInstanceIds);
        var yearlyToo = view == LateRowsOf.Month;

        // The order and the seeks are fixed. Left to itself the server chose by the statistics of whatever else the month holds: it looked
        // up the rows of all tables of the month for one table (2,944 pages instead of 10). First the approved tables, then their rows.
        return await db.Database.SqlQuery<LateRow>($"""
            SELECT r.TableInstanceId, r.Id AS RowId
            FROM  (SELECT ti.Id, a.ApprovedRowMark
                   FROM   OPENJSON({ids}) x
                   JOIN   doc.TableInstance ti    ON ti.PeriodKey = {period} AND ti.Id = CAST(x.[value] AS bigint) AND ti.SheetCopyId IS NULL
                   JOIN   doc.Document d          ON d.Id = ti.DocumentId
                   JOIN   cfg.TableDef td         ON td.Id = ti.TableDefId
                   JOIN   cfg.SheetDef sd         ON sd.Id = td.SheetDefId
                   JOIN   cfg.TemplateVersion v   ON v.Id = sd.TemplateVersionId AND v.WorkflowMode <> {(byte)WorkflowMode.None}
                                                 AND ({yearlyToo} = 1 OR v.Layout <> {(byte)TemplateLayout.YearWithMonthColumns})
                   JOIN   wf.ApprovalState a      ON a.DocumentId = ti.DocumentId AND a.SheetDefId = td.SheetDefId AND a.PeriodKey = {period}
                                                 AND a.SheetCopyId IS NULL AND a.Status = {(byte)DocumentStatus.Approved}
                   WHERE  NOT EXISTS (SELECT 1 FROM doc.Period p
                                      WHERE p.ProjectId = d.ProjectId AND p.PeriodKey > {yearStart} AND p.PeriodKey < {period})) t
            JOIN   doc.TableRow r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                                                  ON r.PeriodKey = {period} AND r.TableInstanceId = t.Id AND r.IsDeleted = 0
                                                 AND r.RowDefId IS NULL AND r.Id > t.ApprovedRowMark
            OPTION (FORCE ORDER, LOOP JOIN)
            """).ToListAsync(ct).ConfigureAwait(false);
    }
}
