// src/Ecr.Infrastructure/Persistence/LateRowReader.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>A row that is later than the approval of its month.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="RowId">Row.</param>
internal sealed record LateRow(long TableInstanceId, long RowId);

/// <summary><see cref="LateRowRule"/> for the rows of table instances, in one command; a year that lies in the archive takes a second one.</summary>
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

        var rows = await SendAsync(LiveSql, tableInstanceIds).ConfigureAwait(false);
        List<long> archived = [.. rows.Where(r => r.RowId == 0).Select(r => r.TableInstanceId)];
        if (archived.Count == 0)
        {
            return rows;
        }

        List<long> live = [.. tableInstanceIds.Except(archived)];
        return
        [
            .. await SendAsync(ArchiveSql, archived).ConfigureAwait(false),
            .. live.Count == 0 ? [] : await OfInstancesAsync(db, router, live, periodKey, view, ct).ConfigureAwait(false),
        ];

        Task<List<LateRow>> SendAsync(string text, IReadOnlyCollection<long> ids)
            => db.Database
                .SqlQueryRaw<LateRow>(
                    text, JsonSerializer.Serialize(ids), periodKey.Value, (byte)WorkflowMode.None, view == LateRowsOf.Month,
                    (byte)TemplateLayout.YearWithMonthColumns, (byte)DocumentStatus.Approved, periodKey.Year * 100, ArchiveRun.ToArchive)
                .ToListAsync(ct);
    }

    private const string OfApprovedFirstMonthSql = """
               JOIN   doc.Document d          ON d.Id = ti.DocumentId
               JOIN   cfg.TableDef td         ON td.Id = ti.TableDefId
               JOIN   cfg.SheetDef sd         ON sd.Id = td.SheetDefId
               JOIN   cfg.TemplateVersion v   ON v.Id = sd.TemplateVersionId AND v.WorkflowMode <> {2}
                                             AND ({3} = 1 OR v.Layout <> {4})
               JOIN   wf.ApprovalState a      ON a.DocumentId = ti.DocumentId AND a.SheetDefId = td.SheetDefId AND a.PeriodKey = {1}
                                             AND a.SheetCopyId IS NULL AND a.Status = {5}
               WHERE  NOT EXISTS (SELECT 1 FROM doc.Period p
                                  WHERE p.ProjectId = d.ProjectId AND p.PeriodKey > {6} AND p.PeriodKey < {1})
        """;

    private const string LaterRowsSql = """
        r.PeriodKey = {1} AND r.TableInstanceId = t.Id AND r.IsDeleted = 0 AND r.RowDefId IS NULL AND r.Id > t.ApprovedRowMark
        """;

    // Not among the live tables, or only a part of it is, left there by a return that stopped.
    // The late columns ask the same: LateColumnReader.
    internal const string InArchiveSql = """
        FROM   OPENJSON({0}) x
        WHERE  NOT EXISTS (SELECT 1 FROM doc.TableInstance li WITH (FORCESEEK) JOIN doc.Document ld WITH (FORCESEEK) ON ld.Id = li.DocumentId
                           WHERE li.PeriodKey = {1} AND li.Id = CAST(x.[value] AS bigint)
                             AND ISNULL((SELECT TOP (1) ar.Direction FROM itg.ArchiveRun ar
                                         WHERE ar.ProjectId = ld.ProjectId AND ar.Status = 'Completed'
                                           AND ar.FromPeriodKey <= {1} AND ar.ToPeriodKey >= {1}
                                         ORDER BY ar.StartedAt DESC, ar.Id DESC), '') <> {7})
        """;

    // When the archive holds some of the instances, these come back instead, each with the row 0; so a live year sends no command that
    // names the archive. The order and the seeks of the live rows are fixed. Left to itself the server chose by the statistics of whatever
    // else the month holds: it looked up the rows of all tables of the month for one table. First the approved tables, then their rows.
    private const string LiveSql = $$"""
        IF EXISTS (SELECT 1
        {{InArchiveSql}})
        SELECT DISTINCT CAST(x.[value] AS bigint) AS TableInstanceId, CAST(0 AS bigint) AS RowId
        {{InArchiveSql}};
        ELSE
        SELECT r.TableInstanceId, r.Id AS RowId
        FROM  (SELECT ti.Id, a.ApprovedRowMark
               FROM   OPENJSON({0}) x
               JOIN   doc.TableInstance ti    ON ti.PeriodKey = {1} AND ti.Id = CAST(x.[value] AS bigint) AND ti.SheetCopyId IS NULL
        {{OfApprovedFirstMonthSql}}) t
        JOIN   doc.TableRow r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
          ON   {{LaterRowsSql}}
        OPTION (FORCE ORDER, LOOP JOIN);
        """;

    private const string ArchiveSql = $$"""
        SELECT r.TableInstanceId, r.Id AS RowId
        FROM  (SELECT ti.Id, a.ApprovedRowMark
               FROM   OPENJSON({0}) x
               JOIN   arc.TableInstance ti    ON ti.PeriodKey = {1} AND ti.Id = CAST(x.[value] AS bigint) AND ti.SheetCopyId IS NULL
        {{OfApprovedFirstMonthSql}}) t
        JOIN   arc.TableRow r
          ON   {{LaterRowsSql}}
        """;
}
