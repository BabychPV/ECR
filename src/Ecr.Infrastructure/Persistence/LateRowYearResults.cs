using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Results of the whole year that a row does not get: they are worked out in the first month, and that month was approved before the row
/// was added (<see cref="LateRowRule"/>). No run writes such an entry, because a run leaves the approved sheet out; it is read from the
/// approval and the rows, so it goes by itself when the month is reopened. One entry per column.
/// </summary>
internal static class LateRowYearResults
{
    /// <summary>
    /// The columns, after a source <c>x</c> of documents (<c>d</c> - document, <c>j</c> - project) for the months <c>@lateFrom</c> to
    /// <c>@lateTo</c>: <c>a</c> - approval, <c>s</c> - sheet, <c>t</c> - table, <c>c</c> - column, <c>b</c> - binding, <c>late</c> - the first
    /// row and the number of rows without a current result.
    /// </summary>
    /// <remarks>The order is fixed: the approvals of a document are few, and only the approved sheets of the first month ask for rows.</remarks>
    public const string ColumnsSql = $"""
        INNER LOOP JOIN wf.ApprovalState a WITH (FORCESEEK, INDEX(IX_ApprovalState_Document))
          ON a.DocumentId = x.d AND a.PeriodKey >= @lateFrom AND a.PeriodKey <= @lateTo AND a.SheetCopyId IS NULL
             AND a.Status = 2 AND a.ApprovedRowMark IS NOT NULL                                                    -- 2: Approved
        INNER LOOP JOIN cfg.SheetDef s ON s.Id = a.SheetDefId
        INNER LOOP JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId AND v.Layout = 1 AND v.WorkflowMode <> 1   -- 1: YearWithMonthColumns, 1: None
        INNER LOOP JOIN cfg.TableDef t ON t.SheetDefId = s.Id AND t.IsDeleted = 0
        INNER LOOP JOIN cfg.CalculationBinding b ON b.TableDefId = t.Id AND b.IsActive = 1
        INNER LOOP JOIN cfg.ColumnDef c ON c.Id = b.ColumnDefId AND c.DataType = @calculated AND c.IsMonthColumn = 0 AND c.IsDeleted = 0
        INNER LOOP JOIN doc.TableInstance i ON i.PeriodKey = a.PeriodKey AND i.DocumentId = a.DocumentId AND i.TableDefId = t.Id AND i.SheetCopyId IS NULL
        CROSS APPLY (SELECT MIN(r.RowKey) AS firstRow, COUNT(*) AS n
                     FROM doc.TableRow r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                     WHERE r.PeriodKey = a.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0 AND r.RowDefId IS NULL
                       AND r.Id > a.ApprovedRowMark
                       -- An administrator may calculate an approved month too.
                       AND NOT EXISTS (SELECT 1 FROM calc.MethodologyVersion mv
                                       JOIN calc.CalculationResult q ON q.PeriodKey = a.PeriodKey AND q.DocumentId = a.DocumentId
                                            AND q.MethodologyVersionId = mv.Id AND q.OutputCode = b.OutputCode
                                       JOIN calc.CalculationRun run ON run.Id = q.CalculationRunId AND run.Status = N'{CalculationRun.CurrentStatus}'
                                       WHERE mv.MethodologyId = b.MethodologyId AND q.TableInstanceId = i.Id AND q.SourceRowKey = r.RowKey)) late
        WHERE late.n > 0
          AND NOT EXISTS (SELECT 1 FROM doc.Period p WHERE p.ProjectId = x.j AND p.PeriodKey > a.PeriodKey / 100 * 100 AND p.PeriodKey < a.PeriodKey)
        """;

    private const string ListSql = $"""
        SELECT a.PeriodKey, t.Id AS TableDefId, t.Code AS TableCode, c.Id AS ColumnDefId, c.Code AS ColumnCode, b.MethodologyId,
               (SELECT m.Code FROM calc.Methodology m WHERE m.Id = b.MethodologyId) AS MethodologyCode, late.firstRow AS FirstRowKey, late.n AS [Rows], ISNULL(a.ApprovedAt, a.SubmittedAt) AS ApprovedAt
        FROM (SELECT d.Id AS d, d.ProjectId AS j FROM doc.Document d WHERE d.Id = @document) x
        {ColumnsSql}
        """;

    /// <summary>The entries of the months, in the order of tables and columns.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months of one or more years.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>One command, and one more for the headers of the columns when there is something to name.</remarks>
    public static async Task<ILookup<int, CalculationIssueRow>> ListAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var found = periodKeys.Count == 0
            ? []
            : (await db.Database
                    .SqlQueryRaw<Found>(
                        ListSql,
                        new Microsoft.Data.SqlClient.SqlParameter("@document", documentId),
                        new Microsoft.Data.SqlClient.SqlParameter("@lateFrom", periodKeys.Min()),
                        new Microsoft.Data.SqlClient.SqlParameter("@lateTo", periodKeys.Max()),
                        new Microsoft.Data.SqlClient.SqlParameter("@calculated", (byte)CellDataType.Calculated))
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .FindAll(f => periodKeys.Contains(f.PeriodKey));
        if (found.Count == 0)
        {
            return Array.Empty<CalculationIssueRow>().ToLookup(_ => 0);
        }

        var ids = found.Select(f => f.ColumnDefId).Distinct().ToList();
        var headers = await db.ColumnDefs.AsNoTracking().Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.HeaderL10n, ct).ConfigureAwait(false);
        return found
            .OrderBy(f => f.PeriodKey).ThenBy(f => f.TableDefId).ThenBy(f => f.ColumnCode, StringComparer.Ordinal)
            .ToLookup(
                f => f.PeriodKey,
                f => new CalculationIssueRow(
                    f.TableDefId, f.TableCode, SheetCopyId: null, RowNumber: 0, f.FirstRowKey, ICalculationIssueStore.YearResultMissing,
                    f.MethodologyCode, DateTime.SpecifyKind(f.ApprovedAt, DateTimeKind.Utc), f.MethodologyId, f.ColumnCode, Digits(f.PeriodKey % 100),
                    f.Rows)
                {
                    HeldColumn = new CalculationIssueColumn(f.ColumnDefId, f.ColumnCode, headers[f.ColumnDefId]),
                });

        static string Digits(int month) => string.Concat(Enumerable.Range(1, 12).Select(m => m == month ? '1' : '0'));
    }

    private sealed record Found(
        int PeriodKey, int TableDefId, string TableCode, int ColumnDefId, string ColumnCode, int MethodologyId, string MethodologyCode,
        string FirstRowKey, int Rows, DateTime ApprovedAt);
}
