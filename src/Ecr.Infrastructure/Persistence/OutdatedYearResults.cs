using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Results of the whole year that stay as they were, because the first month, where they are worked out, is approved and what the
/// methodologies of its sheet read in another month was changed since. A run leaves the approved sheet out before it works anything out, so
/// it cannot store such an entry; it is read from the approval and the mark "out of date", and goes by itself when the month is
/// reopened. One entry per column.
/// </summary>
/// <remarks>
/// The mark (<see cref="CellChangeOrigins.ReadByOtherMonth"/>) is written per sheet, so a column of the sheet that does not read the change
/// is named too, and the number itself may turn out the same: the text says only that an input was changed. A value put back is no change, as in
/// <see cref="ApprovedReadsMark"/>; the mark itself stays. Where a run has compared the numbers
/// (<see cref="ICalculationIssueStore.YearResultHeld"/>), its entry stands alone.
/// </remarks>
internal static class OutdatedYearResults
{
    /// <summary>
    /// After a source <c>x</c> of documents (<c>d</c> - document, <c>j</c> - project) for the months <c>@lateFrom</c> to <c>@lateTo</c>:
    /// <c>a</c> - approvals of original sheets in the first month of a year layout, <c>s</c> - sheet, <c>v</c> - template version.
    /// </summary>
    public const string ApprovalsSql = """
        INNER LOOP JOIN wf.ApprovalState a WITH (FORCESEEK, INDEX(IX_ApprovalState_Document))
          ON a.DocumentId = x.d AND a.PeriodKey >= @lateFrom AND a.PeriodKey <= @lateTo AND a.SheetCopyId IS NULL AND a.Status = 2   -- 2: Approved
        INNER LOOP JOIN cfg.SheetDef s ON s.Id = a.SheetDefId
        INNER LOOP JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId AND v.Layout = 1 AND v.WorkflowMode <> 1   -- 1: YearWithMonthColumns, 1: None
             AND NOT EXISTS (SELECT 1 FROM doc.Period p WHERE p.ProjectId = x.j AND p.PeriodKey > a.PeriodKey / 100 * 100 AND p.PeriodKey < a.PeriodKey)
        """;

    /// <summary>
    /// After the approvals <c>a</c> of <see cref="ApprovalsSql"/> and the project <c>x.j</c>: <c>t</c> - table, <c>b</c> - binding,
    /// <c>c</c> - column, <c>mark</c> - since when, <c>shown</c> - the first row and the number of rows the approval covers.
    /// </summary>
    /// <remarks>
    /// The order is fixed: only the approved sheets of a first month ask for a mark, and only the marked ones ask for more. A later run that
    /// carried the approved numbers over starts after the mark but keeps the moment of their inputs (<c>InputsAsOfUtc</c>).
    /// That moment may also come from another approved sheet, so a change before the approval counts only when the approval itself was
    /// confirmed with old numbers (<see cref="ApprovedNumbersMoment"/>) and the change came after they were calculated. Approvals from before that
    /// was recorded say nothing, and such a change stays unnamed there. The runs are not asked: they have no index by document.
    /// </remarks>
    public static readonly string ColumnsSql = $"""
        CROSS APPLY (SELECT TOP (1) r.StartedAt, ISNULL(r.InputsAsOfUtc, r.StartedAt) AS inputs
                     FROM calc.CalculationRun r
                     WHERE r.ProjectId = x.j AND r.PeriodKey = a.PeriodKey AND r.Status = N'{CalculationRun.CurrentStatus}'
                       AND (r.DocumentId = a.DocumentId OR r.DocumentId IS NULL)
                     ORDER BY CASE WHEN r.DocumentId IS NULL THEN 1 ELSE 0 END, r.Id DESC) run   -- a run of the document before one of the project
        CROSS APPLY (SELECT MIN(rc.ChangedAt) AS since
                     FROM aud.RowChange rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                     WHERE rc.DocumentId = a.DocumentId AND rc.PeriodKey = a.PeriodKey AND rc.ChangedAt > run.inputs AND rc.Origin = N'{CellChangeOrigins.ReadByOtherMonth}'
                       AND (rc.ChangedAt > run.StartedAt OR rc.ChangedAt > a.ApprovedAt
                            OR rc.ChangedAt > {ApprovedNumbersMoment.OfOldNumbers("a")})
                       AND EXISTS (SELECT 1 FROM cfg.TableDef mt WHERE mt.Id = rc.TableDefId AND mt.SheetDefId = a.SheetDefId)) mark
        INNER LOOP JOIN cfg.TableDef t ON t.SheetDefId = a.SheetDefId AND t.IsDeleted = 0
        INNER LOOP JOIN cfg.CalculationBinding b ON b.TableDefId = t.Id AND b.IsActive = 1
        INNER LOOP JOIN cfg.ColumnDef c ON c.Id = b.ColumnDefId AND c.DataType = @calculated AND c.IsMonthColumn = 0 AND c.IsDeleted = 0
        INNER LOOP JOIN doc.TableInstance i ON i.PeriodKey = a.PeriodKey AND i.DocumentId = a.DocumentId AND i.TableDefId = t.Id AND i.SheetCopyId IS NULL
        CROSS APPLY (SELECT MIN(r.RowKey) AS firstRow, COUNT(*) AS n
                     FROM doc.TableRow r
                     WHERE r.PeriodKey = a.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
                       AND (r.RowDefId IS NOT NULL OR a.ApprovedRowMark IS NULL OR r.Id <= a.ApprovedRowMark)) shown
        WHERE mark.since IS NOT NULL AND shown.n > 0
          -- A column added after the approval has no number that could be out of date: LateRowYearResults names it.
          AND NOT {LateRowYearResults.LateColumn}
          -- Changed was not only a row of this table that was added after the approval: that one is named by LateRowYearResults.
          AND (EXISTS (SELECT 1 FROM doc.Period p
                       JOIN aud.RowChange gone WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                         ON gone.DocumentId = a.DocumentId AND gone.PeriodKey = p.PeriodKey AND gone.ChangedAt > run.inputs AND gone.Action = 2   -- 2: Deleted
                       WHERE p.ProjectId = x.j AND p.PeriodKey > a.PeriodKey AND p.PeriodKey < (a.PeriodKey / 100 + 1) * 100)
               OR EXISTS (SELECT 1 FROM doc.Period p
                          JOIN aud.CellChange e WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                            ON e.DocumentId = a.DocumentId AND e.PeriodKey = p.PeriodKey AND e.ChangedAt > run.inputs
                          LEFT JOIN doc.TableRow er ON er.PeriodKey = e.PeriodKey AND er.Id = e.TableRowId
                          -- A value put back is no change: the first old value since then against the value of today, numbers as numbers.
                          CROSS APPLY (SELECT TOP (1) f.OldValue
                                       FROM aud.CellChange f WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                       WHERE f.DocumentId = e.DocumentId AND f.TableRowId = e.TableRowId AND f.ColumnDefId = e.ColumnDefId
                                         AND f.PeriodKey = e.PeriodKey AND f.ChangedAt > run.inputs
                                       ORDER BY f.ChangedAt, f.Id) was
                          CROSS APPLY (SELECT TOP (1) l.NewValue
                                       FROM aud.CellChange l WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                       WHERE l.DocumentId = e.DocumentId AND l.TableRowId = e.TableRowId AND l.ColumnDefId = e.ColumnDefId
                                         AND l.PeriodKey = e.PeriodKey AND l.ChangedAt > run.inputs
                                       ORDER BY l.ChangedAt DESC, l.Id DESC) today
                          WHERE p.ProjectId = x.j AND p.PeriodKey > a.PeriodKey AND p.PeriodKey < (a.PeriodKey / 100 + 1) * 100
                            AND ISNULL(was.OldValue, N'') <> ISNULL(today.NewValue, N'')
                            AND NOT (TRY_CONVERT(decimal(38, 12), was.OldValue) IS NOT NULL AND TRY_CONVERT(decimal(38, 12), today.NewValue) IS NOT NULL
                                     AND TRY_CONVERT(decimal(38, 12), was.OldValue) = TRY_CONVERT(decimal(38, 12), today.NewValue)
                                     AND EXISTS (SELECT 1 FROM cfg.ColumnDef ec WHERE ec.Id = e.ColumnDefId AND ec.DataType <> 0))   -- 0: String
                            AND NOT EXISTS (SELECT 1 FROM doc.TableInstance ei
                                            JOIN doc.TableRow late ON late.PeriodKey = a.PeriodKey AND late.TableInstanceId = i.Id AND late.RowKey = er.RowKey
                                                 AND late.IsDeleted = 0 AND late.RowDefId IS NULL AND late.Id > a.ApprovedRowMark
                                            WHERE ei.PeriodKey = er.PeriodKey AND ei.Id = er.TableInstanceId AND ei.TableDefId = t.Id)))
          AND NOT EXISTS (SELECT 1 FROM calc.CalculationIssue h
                          WHERE h.DocumentId = a.DocumentId AND h.PeriodKey = a.PeriodKey AND h.TableDefId = t.Id AND h.SheetCopyId IS NULL
                            AND h.Kind = N'{CalculationIssue.YearResultHeldKind}' AND h.StepCode = c.Code)
        """;

    /// <summary>
    /// The entries as more rows of the statement of <see cref="LateRowYearResults"/>, which asks about the same approval already: a document
    /// without an approved first month costs no command of its own. <c>Since</c> tells them apart.
    /// </summary>
    public static readonly string ListSql = $"""
        SELECT a.DocumentId, x.j, s.TemplateVersionId, i.Id, CAST(0 AS bigint), 0, c.Code, CAST(0 AS bit), a.PeriodKey, t.Id, t.Code, c.Id, c.Code, b.MethodologyId,
               (SELECT m.Code FROM calc.Methodology m WHERE m.Id = b.MethodologyId), shown.firstRow, shown.n, ISNULL(a.ApprovedAt, a.SubmittedAt), mark.since
        FROM (SELECT d.Id AS d, d.ProjectId AS j
              FROM (SELECT DISTINCT CAST(k.value AS bigint) AS id FROM OPENJSON(@lateDocuments) k) w
              JOIN doc.Document d ON d.Id = w.id) x
        {ApprovalsSql}
        {ColumnsSql}
        """;

    /// <summary>The entry of a column; "every month" in <c>ErrorCode</c>: the caller leaves the approved ones and names the column.</summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="tableCode">Its code.</param>
    /// <param name="columnCode">Column.</param>
    /// <param name="methodology">Methodology of the binding.</param>
    /// <param name="rows">The first row and the number of rows.</param>
    /// <param name="since">When what is read in another month was changed.</param>
    public static CalculationIssueRow Entry(
        int tableDefId, string tableCode, string columnCode, (int Id, string Code) methodology, (string First, int Count) rows, DateTime since)
        => new(
            tableDefId, tableCode, SheetCopyId: null, RowNumber: 0, rows.First, ICalculationIssueStore.YearResultOutdated,
            methodology.Code, DateTime.SpecifyKind(since, DateTimeKind.Utc), methodology.Id, columnCode, new string('1', 12), rows.Count);
}
