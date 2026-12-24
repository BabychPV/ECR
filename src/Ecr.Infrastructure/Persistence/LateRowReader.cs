// src/Ecr.Infrastructure/Persistence/LateRowReader.cs
using System.Runtime.CompilerServices;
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

/// <summary><see cref="LateRowRule"/> for the rows of table instances, in one command; in two for a year that lies in the archive.</summary>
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

        var ids = JsonSerializer.Serialize(tableInstanceIds);
        var rows = await RowsAsync(db, inArchive: false, ids, periodKey, view, ct).ConfigureAwait(false);

        // A row 0 says: this instance is not among the live tables, or only a part of it is, left there by a return that stopped.
        List<long> archived = [.. rows.Where(r => r.RowId == 0).Select(r => r.TableInstanceId)];
        if (archived.Count == 0)
        {
            return rows;
        }

        return
        [
            .. rows.Where(r => !archived.Contains(r.TableInstanceId)),
            .. await RowsAsync(db, inArchive: true, JsonSerializer.Serialize(archived), periodKey, view, ct).ConfigureAwait(false),
        ];
    }

    /// <summary>The late rows among the live tables or in the archive; for the live ones also which instances the archive holds.</summary>
    private static Task<List<LateRow>> RowsAsync(
        EcrDbContext db, bool inArchive, string ids, PeriodKey periodKey, LateRowsOf view, CancellationToken ct)
    {
        var (instances, tableRows) = inArchive ? ("arc.TableInstance AS ti", "arc.TableRow AS r") : ("doc.TableInstance AS ti", "doc.TableRow AS r");
        const string ElsewhereSql = """

            UNION ALL
            SELECT CAST(x.[value] AS bigint), CAST(0 AS bigint)
            FROM   OPENJSON({0}) x
            WHERE  NOT EXISTS (SELECT 1 FROM doc.TableInstance li JOIN doc.Document ld ON ld.Id = li.DocumentId
                               WHERE li.PeriodKey = {1} AND li.Id = CAST(x.[value] AS bigint)
                                 AND ISNULL((SELECT TOP (1) ar.Direction FROM itg.ArchiveRun ar
                                             WHERE ar.ProjectId = ld.ProjectId AND ar.Status = 'Completed'
                                               AND ar.FromPeriodKey <= {1} AND ar.ToPeriodKey >= {1}
                                             ORDER BY ar.StartedAt DESC, ar.Id DESC), '') <> {7})
            """;
        var text = $$"""
            SELECT r.TableInstanceId, r.Id AS RowId
            FROM   OPENJSON({0}) x
            JOIN   {{instances}} ON ti.PeriodKey = {1} AND ti.Id = CAST(x.[value] AS bigint) AND ti.SheetCopyId IS NULL
            JOIN   doc.Document d          ON d.Id = ti.DocumentId
            JOIN   cfg.TableDef td         ON td.Id = ti.TableDefId
            JOIN   cfg.SheetDef sd         ON sd.Id = td.SheetDefId
            JOIN   cfg.TemplateVersion v   ON v.Id = sd.TemplateVersionId AND v.WorkflowMode <> {2}
                                          AND ({3} = 1 OR v.Layout <> {4})
            JOIN   wf.ApprovalState a      ON a.DocumentId = ti.DocumentId AND a.SheetDefId = td.SheetDefId AND a.PeriodKey = {1}
                                          AND a.SheetCopyId IS NULL AND a.Status = {5}
            JOIN   {{tableRows}} ON r.PeriodKey = {1} AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
                                          AND r.RowDefId IS NULL AND r.Id > a.ApprovedRowMark
            WHERE  NOT EXISTS (SELECT 1 FROM doc.Period p
                               WHERE p.ProjectId = d.ProjectId AND p.PeriodKey > {6} AND p.PeriodKey < {1})
            """ + (inArchive ? string.Empty : ElsewhereSql);
        return db.Database
            .SqlQuery<LateRow>(FormattableStringFactory.Create(
                text, ids, periodKey.Value, (byte)WorkflowMode.None, view == LateRowsOf.Month, (byte)TemplateLayout.YearWithMonthColumns,
                (byte)DocumentStatus.Approved, periodKey.Year * 100, ArchiveRun.ToArchive))
            .ToListAsync(ct);
    }
}
