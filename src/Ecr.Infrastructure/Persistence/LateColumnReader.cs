// src/Ecr.Infrastructure/Persistence/LateColumnReader.cs
using System.Text.Json;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="LateColumnRule"/> for table instances, in one command; a year that lies in the archive takes a second one.</summary>
internal static class LateColumnReader
{
    /// <summary>The late columns of the instances.</summary>
    /// <param name="db">Context.</param>
    /// <param name="tableInstanceIds">Table instances of the month.</param>
    /// <param name="periodKey">The month.</param>
    /// <param name="view">What the values are read for.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<LateColumn>> OfInstancesAsync(
        EcrDbContext db, IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, LateRowsOf view, CancellationToken ct)
    {
        if (tableInstanceIds.Count == 0)
        {
            return [];
        }

        var marks = await SendAsync(LiveSql, tableInstanceIds).ConfigureAwait(false);
        List<long> archived = [.. marks.Where(m => m.ColumnDefId == 0).Select(m => m.TableInstanceId)];
        if (archived.Count > 0)
        {
            List<long> live = [.. tableInstanceIds.Except(archived)];
            marks =
            [
                .. await SendAsync(ArchiveSql, archived).ConfigureAwait(false),
                .. live.Count == 0 ? [] : await SendAsync(LiveSql, live).ConfigureAwait(false),
            ];
        }

        return marks.Count == 0
            ? []
            : LateColumnRule.Of(view, periodKey, marks.Select(m => new LateColumnMark(
                m.TableInstanceId, m.TableDefId, m.ColumnDefId, m.PeriodKey, (DocumentStatus)m.Status, (WorkflowMode)m.WorkflowMode)
            {
                MonthsOfYearPage = m.MonthsOfYearPage,
            }));

        // The numbers of {0}, {1} and {7} are those of LateRowReader.InArchiveSql.
        Task<List<MarkRow>> SendAsync(string text, IReadOnlyCollection<long> ids)
            => db.Database
                .SqlQueryRaw<MarkRow>(
                    text, JsonSerializer.Serialize(ids), periodKey.Value, periodKey.Year * 100, view == LateRowsOf.Page,
                    (byte)TemplateLayout.YearWithMonthColumns, (byte)TableLayoutKind.MonthsInColumns, (byte)TableLayoutKind.PerPeriodInstance,
                    ArchiveRun.ToArchive)
                .ToListAsync(ct);
    }

    /// <summary>The late columns of the months of a document; one command, the archive has no part in it: approvals stay where they are.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<LateColumnOfMonth>> OfMonthsAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var marks = await (
                from a in db.ApprovalStates.AsNoTracking()
                join m in db.ApprovedLateColumns.AsNoTracking() on a.Id equals m.ApprovalStateId
                join c in db.ColumnDefs.AsNoTracking() on m.ColumnDefId equals c.Id
                join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where a.DocumentId == documentId && a.SheetDefId == s.Id && periodKeys.Contains(a.PeriodKey)
                select new
                {
                    a.PeriodKey,
                    a.SheetCopyId,
                    a.Status,
                    v.WorkflowMode,
                    TableDefId = t.Id,
                    m.ColumnDefId,
                    // The kinds of tables that keep one value for the year, as in MarksSql.
                    IsOncePerYear = v.Layout == TemplateLayout.YearWithMonthColumns && a.SheetCopyId == null
                                    && (t.LayoutKind == TableLayoutKind.MonthsInColumns || t.LayoutKind == TableLayoutKind.PerPeriodInstance),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. marks
                .Where(m => LateColumnRule.IsLate(new LateColumnMark(0, m.TableDefId, m.ColumnDefId, m.PeriodKey, m.Status, m.WorkflowMode)))
                .Select(m => new LateColumnOfMonth(m.PeriodKey, m.TableDefId, m.SheetCopyId, m.ColumnDefId, m.IsOncePerYear)),
        ];
    }

    /// <summary>
    /// The columns that an approval of the document does not have, for every sheet, also one that only reads the column
    /// (<c>VersionMigrationPlan.LateColumnReaders</c>): of one value for the whole year, and since B11 of a page per month too. One command.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<LateColumnOfApproval>> OfApprovalsAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        // By approval, and said so: asked without the seek, the server read the pairs of all documents for one month.
        var pairs = db.ApprovedLateColumns.FromSqlRaw("SELECT x.* FROM wf.ApprovedLateColumn AS x WITH (FORCESEEK)").AsNoTracking();
        var marks = await (
                from a in db.ApprovalStates.AsNoTracking()
                join m in pairs on a.Id equals m.ApprovalStateId
                join c in db.ColumnDefs.AsNoTracking() on m.ColumnDefId equals c.Id
                join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where a.DocumentId == documentId && a.SheetCopyId == null && periodKeys.Contains(a.PeriodKey)
                select new
                {
                    a.PeriodKey,
                    a.SheetDefId,
                    a.ApprovedAt,
                    a.Status,
                    v.WorkflowMode,
                    TableDefId = t.Id,
                    m.ColumnDefId,
                    // The kinds of tables that keep one value for the year, as in MarksSql.
                    IsOncePerYear = v.Layout == TemplateLayout.YearWithMonthColumns
                                    && (t.LayoutKind == TableLayoutKind.MonthsInColumns || t.LayoutKind == TableLayoutKind.PerPeriodInstance),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. marks
                .Where(m => LateColumnRule.IsLate(new LateColumnMark(0, m.TableDefId, m.ColumnDefId, m.PeriodKey, m.Status, m.WorkflowMode)))
                .Select(m => new LateColumnOfApproval(m.PeriodKey, m.SheetDefId, m.ColumnDefId, m.ApprovedAt, m.IsOncePerYear)),
        ];
    }

    /// <summary>A column that the approval of a sheet in a month does not have.</summary>
    /// <param name="PeriodKey">The approved month.</param>
    /// <param name="SheetDefId">The approved sheet; the column may be of another one.</param>
    /// <param name="ColumnDefId">The column.</param>
    /// <param name="ApprovedAt">When the sheet was approved: the column is newer. <c>null</c> - not known.</param>
    /// <param name="IsOncePerYear">One value serves the whole year; otherwise every month keeps its own.</param>
    internal sealed record LateColumnOfApproval(int PeriodKey, int SheetDefId, int ColumnDefId, DateTime? ApprovedAt, bool IsOncePerYear);

    /// <summary>A mark as the server sends it.</summary>
    internal sealed record MarkRow(
        long TableInstanceId, int TableDefId, int ColumnDefId, int PeriodKey, byte Status, byte WorkflowMode, int MonthsOfYearPage);

    // One page and one value serve the whole year: the sheet of a yearly version, not its copy, and the kinds of tables that
    // MonthColumnRouter keeps once for the year. Only then are the approvals of the other months read. The state and the mode are not
    // judged here, the rule does it.
    private const string MarksSql = """
        JOIN   doc.Document d          ON d.Id = ti.DocumentId
        JOIN   cfg.TableDef td         ON td.Id = ti.TableDefId
        JOIN   cfg.SheetDef sd         ON sd.Id = td.SheetDefId
        JOIN   cfg.TemplateVersion v   ON v.Id = sd.TemplateVersionId
        CROSS APPLY (SELECT CASE WHEN {3} = 1 AND v.Layout = {4} AND ti.SheetCopyId IS NULL AND td.LayoutKind IN ({5}, {6})
                                 THEN 1 ELSE 0 END AS OfYear) page
        JOIN   wf.ApprovalState a      ON a.DocumentId = ti.DocumentId AND a.SheetDefId = td.SheetDefId
                                      AND a.PeriodKey >= CASE page.OfYear WHEN 1 THEN {2} ELSE {1} END
                                      AND a.PeriodKey <= CASE page.OfYear WHEN 1 THEN {2} + 99 ELSE {1} END
                                      AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
        JOIN   wf.ApprovedLateColumn m ON m.ApprovalStateId = a.Id
        JOIN   cfg.ColumnDef c         ON c.Id = m.ColumnDefId AND c.TableDefId = td.Id
        """;

    private const string FieldsSql = """
        SELECT ti.Id AS TableInstanceId, td.Id AS TableDefId, c.Id AS ColumnDefId, a.PeriodKey, a.Status, v.WorkflowMode,
               CASE page.OfYear WHEN 1 THEN (SELECT COUNT(*) FROM doc.Period p
                                             WHERE p.ProjectId = d.ProjectId AND p.PeriodKey > {2} AND p.PeriodKey <= {2} + 99)
                    ELSE 0 END AS MonthsOfYearPage
        FROM   OPENJSON({0}) x
        """;

    // Most installations have no mark at all: then the first look ends it. When the archive holds some of the instances, these come
    // back instead, each with the column 0; so a live year sends no command that names the archive.
    private const string LiveSql = $$"""
        IF NOT EXISTS (SELECT 1 FROM wf.ApprovedLateColumn)
        SELECT CAST(0 AS bigint) AS TableInstanceId, 0 AS TableDefId, 0 AS ColumnDefId, 0 AS PeriodKey, CAST(0 AS tinyint) AS Status,
               CAST(0 AS tinyint) AS WorkflowMode, 0 AS MonthsOfYearPage
        WHERE  1 = 0;
        ELSE IF EXISTS (SELECT 1
        {{LateRowReader.InArchiveSql}})
        SELECT DISTINCT CAST(x.[value] AS bigint) AS TableInstanceId, 0 AS TableDefId, 0 AS ColumnDefId, 0 AS PeriodKey,
               CAST(0 AS tinyint) AS Status, CAST(0 AS tinyint) AS WorkflowMode, 0 AS MonthsOfYearPage
        {{LateRowReader.InArchiveSql}};
        ELSE
        {{FieldsSql}}
        JOIN   doc.TableInstance ti    ON ti.PeriodKey = {1} AND ti.Id = CAST(x.[value] AS bigint)
        {{MarksSql}}
        OPTION (FORCE ORDER, LOOP JOIN);
        """;

    private const string ArchiveSql = $$"""
        {{FieldsSql}}
        JOIN   arc.TableInstance ti    ON ti.PeriodKey = {1} AND ti.Id = CAST(x.[value] AS bigint)
        {{MarksSql}}
        """;
}
