namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-registry-use-complete: the part of "a registry changed after the calculation" that comes from the formulas of the template. One text
/// for all readers: the list, the card, the map of a month and the results panels.
/// </summary>
/// <remarks>
/// <para>
/// A template formula writes a cell, not a row of <c>calc.CalculationResult</c>. So the run is not looked for by its results: it is the
/// newest current run of the document or of its whole project in the month, and the registries are those that the live formulas of the
/// tables of the document read (<c>cfg.RegistryUse</c>, <c>SourceKind = 0</c>). A month without a run has no line.
/// </para>
/// <para>
/// ⛔ Two kinds of run are read separately (<c>UNION ALL</c>): with one condition "own or of the project" the whole month becomes
/// documents × runs. The formulas are grouped by table first: their number does not multiply by the documents.
/// </para>
/// </remarks>
internal static class StaleFormulaRegistries
{
    /// <summary>Lines "document, moment of the change" - a branch of a query that is narrowed or composed by its caller (the list).</summary>
    /// <param name="documents">Source with <c>dd.Id</c> and <c>dd.ProjectId</c>.</param>
    /// <param name="period">Period as it is written in the statement (a parameter).</param>
    /// <remarks>
    /// The registries are joined by hash: composed into another query it has poor estimates. ⛔ The hash key is the table, never the document:
    /// a caller that narrows the query to one document makes the document a constant, the hash join loses its only key and SQL Server
    /// refuses the whole statement (Msg 8622). It ends with a join: a <c>WHERE</c> may follow.
    /// </remarks>
    public static string Branch(string documents, string period) => $"""
        SELECT x.DocumentId AS DocumentId, rd.DataChangedAt AS At
          FROM {NewestRuns(documents, period)} AS x
          JOIN calc.CalculationRun AS r ON r.Id = x.RunId
          JOIN doc.TableInstance AS ti ON ti.DocumentId = x.DocumentId AND ti.PeriodKey = {period}
          INNER HASH JOIN {TableReads} AS reads ON reads.TableDefId = ti.TableDefId
          JOIN cfg.RegistryDef AS rd ON rd.Id = reads.RegistryDefId AND rd.DataChangedAt > {FullCalculation.SinceOrAssumed("r")}
           AND {NotCalculatedSince("rd.DataChangedAt", "r", "ti", period)}
        """;

    /// <summary>
    /// Lines "document, moment of the change" of the months WITHOUT a run that the job of <c>RegistryMonthMarks</c> marked (an entry of
    /// <c>aud.RowChange</c>, origin <c>RegistryChanged</c>) and that no run has calculated since. A seek on the document and the month: the
    /// answer is stored when the registry changes, nothing is worked out here. It ends with a join: a <c>WHERE</c> may follow.
    /// An entry of this origin is always the row-less one, so only columns of <c>IX_RowChange_Document</c> are filtered: a filter on
    /// <c>TableRowId</c> or <c>Action</c> made the card read the whole journal.
    /// </summary>
    /// <param name="documents">Source with <c>dd.Id</c> and <c>dd.ProjectId</c>.</param>
    /// <param name="period">Period as it is written in the statement.</param>
    public static string Runless(string documents, string period) => $"""
        SELECT dd.Id AS DocumentId, m.ChangedAt AS At
          FROM {documents}
          JOIN aud.RowChange AS m
            ON m.DocumentId = dd.Id AND m.PeriodKey = {period} AND m.Origin = N'{Application.Documents.CellChangeOrigins.RegistryChanged}'
           AND {NoRunSince("m", "dd.ProjectId", "dd.Id", period)}
        """;

    /// <summary>The condition "no run of the document (or of its project) in the month started after the entry <paramref name="entry"/>".</summary>
    /// <param name="entry">Alias of the entry of <c>aud.RowChange</c>.</param>
    /// <param name="project">SQL of the project of the document.</param>
    /// <param name="document">SQL of the document.</param>
    /// <param name="period">SQL of the month.</param>
    public static string NoRunSince(string entry, string project, string document, string period) => $"""
        NOT EXISTS (SELECT 1
                      FROM calc.CalculationRun AS nr
                     WHERE nr.ProjectId = {project} AND nr.PeriodKey = {period}
                       AND (nr.DocumentId IS NULL OR nr.DocumentId = {document})
                       AND nr.Status IN (N'Current', N'Superseded', N'Succeeded')
                       AND nr.StartedAt > {entry}.ChangedAt)
        """;

    /// <summary>The same lines for all documents of the month (its map): a table of the month is read once.</summary>
    /// <param name="documents">As in <see cref="Branch"/>.</param>
    /// <param name="period">As in <see cref="Branch"/>.</param>
    public static string BranchOfMonth(string documents, string period) => $"""
        SELECT x.DocumentId AS DocumentId, reads.At AS At
          FROM {Months(documents, period)} AS x
          JOIN (SELECT ti.DocumentId AS DocumentId, ti.TableDefId AS TableDefId, ti.SheetCopyId AS SheetCopyId, tr.At AS At
                  FROM (SELECT reads.TableDefId AS TableDefId, rd.DataChangedAt AS At
                          FROM {TableReads} AS reads
                          JOIN cfg.RegistryDef AS rd ON rd.Id = reads.RegistryDefId
                         WHERE rd.DataChangedAt IS NOT NULL) AS tr
                  JOIN doc.TableInstance AS ti ON ti.TableDefId = tr.TableDefId AND ti.PeriodKey = {period}) AS reads
            ON reads.DocumentId = x.DocumentId AND reads.At > x.Since
         WHERE {NotCalculatedSince("reads.At", "x", "reads", period)}
        """;

    /// <summary>The same lines for a few named documents: nothing is read until a registry is newer than their month.</summary>
    /// <param name="documents">As in <see cref="Branch"/>.</param>
    /// <param name="period">As in <see cref="Branch"/>.</param>
    public static string BranchOfDocuments(string documents, string period) => $"""
        SELECT x.DocumentId AS DocumentId, rd.DataChangedAt AS At
          FROM {ChangedOf(documents, period)}
        """;

    /// <summary>
    /// The changed registries of one document as one value (JSON of <c>MethodologyStore.RegistryChangeRow</c>, at most 50): it is a column
    /// of a statement that runs anyway.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    public static string Json(string document, string period) => $"""
        (SELECT DISTINCT TOP (50) rd.Code AS Code, rd.DataChangedAt AS ChangedAt
           FROM {ChangedOf($"(SELECT d0.Id, d0.ProjectId FROM doc.Document AS d0 WHERE d0.Id = {document}) AS dd", period)}
          ORDER BY rd.Code
            FOR JSON PATH)
        """;

    /// <summary>
    /// <c>x</c>, <c>rd</c> and <c>reads</c> of named documents. ⛔ The registries that changed come first and the tables by an <c>APPLY</c>
    /// with <c>TOP</c>, which cuts nothing but is a barrier: usually no registry is newer than the month, and then no formula is read.
    /// The index is named: with a registry that thousands of formulas read the server looked up each of them with its text.
    /// </summary>
    private static string ChangedOf(string documents, string period) => $"""
        {Months(documents, period)} AS x
          JOIN cfg.RegistryDef AS rd ON rd.DataChangedAt > x.Since
         CROSS APPLY (SELECT DISTINCT TOP (2147483647) ti.TableDefId AS TableDefId, ti.SheetCopyId AS SheetCopyId
                        FROM cfg.RegistryUse AS u
                        JOIN cfg.FormulaDef AS f WITH (INDEX(IX_FormulaDef_Table)) ON f.Id = u.SourceId AND f.IsDeleted = 0
                        JOIN doc.TableInstance AS ti
                          ON ti.TableDefId = f.TableDefId AND ti.PeriodKey = {period} AND ti.DocumentId = x.DocumentId
                       WHERE u.SourceKind = 0 AND u.RegistryDefId = rd.Id) AS reads
         WHERE {NotCalculatedSince("rd.DataChangedAt", "x", "reads", period)}
        """;

    /// <summary>
    /// The newest run of each document and since when its month counts as calculated. ⛔ <c>TOP (2147483647)</c> cuts nothing, it is a barrier
    /// for the optimizer: the moment of a run is looked up once per document. Without it the run was looked up once per document and
    /// registry (a month of 202 documents: 9,900 pages of runs instead of 500).
    /// </summary>
    private static string Months(string documents, string period) => $"""
        (SELECT TOP (2147483647) n.DocumentId AS DocumentId, n.RunId AS RunId, r.StartedAt AS StartedAt,
                       {FullCalculation.SinceOrAssumed("r")} AS Since
                  FROM {NewestRuns(documents, period)} AS n
                  JOIN calc.CalculationRun AS r ON r.Id = n.RunId)
        """;

    /// <summary>
    /// Condition: the change is later than the run, or the run left out the sheet of the table that reads the registry. Otherwise one
    /// approved sheet would keep the whole month out of date for ever, however often the others are calculated.
    /// </summary>
    /// <remarks>
    /// A run leaves out the sheets that are approved when it reads them (it is refused if one is approved later), and all but one if it is
    /// a run of one sheet. The approval at that time comes from the journal; the state alone does not know it once the sheet was
    /// returned and approved again, and an old state may have no journal.
    /// <para>⛔ <c>CASE</c>, not <c>OR</c>: the sheet is looked up only for a change between the moment of the month and the start of its run.</para>
    /// </remarks>
    /// <param name="at">Moment of the change.</param>
    /// <param name="run">Source with <c>StartedAt</c> of the run; <c>x</c> has its id and the document.</param>
    /// <param name="table">Source with <c>TableDefId</c> and <c>SheetCopyId</c> of the table that reads the registry.</param>
    /// <param name="period">Period as it is written in the statement.</param>
    private static string NotCalculatedSince(string at, string run, string table, string period) => $"""
        CASE WHEN {at} > {run}.StartedAt THEN 1
             WHEN EXISTS (SELECT 1
                            FROM cfg.TableDef AS ld
                            JOIN calc.CalculationRun AS lr ON lr.Id = x.RunId
                            LEFT JOIN wf.ApprovalState AS st
                              ON st.DocumentId = x.DocumentId AND st.SheetDefId = ld.SheetDefId AND st.PeriodKey = {period}
                             AND (st.SheetCopyId = {table}.SheetCopyId OR (st.SheetCopyId IS NULL AND {table}.SheetCopyId IS NULL))
                           WHERE ld.Id = {table}.TableDefId
                             AND ({FullCalculation.SinceOfSheet("lr", "ld.SheetDefId")} IS NULL
                                  OR (st.ApprovedAt <= COALESCE(lr.FinishedAt, lr.StartedAt)
                                      AND (st.Status = 2 OR st.ReopenedAt > lr.StartedAt))
                                  OR (SELECT TOP (1) ev.ToStatus
                                        FROM wf.ApprovalEvent AS ev
                                       WHERE ev.DocumentId = x.DocumentId AND ev.PeriodKey = {period} AND ev.SheetDefId = ld.SheetDefId
                                         AND (ev.SheetCopyId = {table}.SheetCopyId OR (ev.SheetCopyId IS NULL AND {table}.SheetCopyId IS NULL))
                                         AND ev.At <= COALESCE(lr.FinishedAt, lr.StartedAt)
                                       ORDER BY ev.At DESC, ev.Id DESC) = 2)) THEN 1
             ELSE 0 END = 1
        """;

    /// <summary>
    /// fx-registry-change-month-without-run: the lines "document, month, table, registry, moment of the change" of the months WITHOUT any
    /// current run (its own or of the whole project) whose template formulas read a registry that changed after the month was calculated by
    /// edits. One text for the card of a document, and for the lists, the map and the impact list that follow it.
    /// </summary>
    /// <param name="where">
    /// The filter of the tables of the month, in the aliases <c>ti</c> (<c>doc.TableInstance</c>) and <c>d</c> (<c>doc.Document</c>); its
    /// parameters are numbered by the caller.
    /// </param>
    /// <param name="instanceHint">
    /// A table hint for <c>ti</c>; the job forces the seek of <c>UQ_TableInstance</c> by month and range of documents, so that each of its
    /// statements reads its own documents only and not the whole month again.
    /// </param>
    /// <remarks>
    /// <para>
    /// The rule (decision of the coordinator, 24.12): a table instance with a live formula that reads the registry (the edge
    /// <c>cfg.RegistryUse</c>, <c>SourceKind = 0</c>), at least one stored calculated value of the formula's column (<c>doc.CellValue.IsCalculated</c>;
    /// a formula without a column - any calculated cell), and no current run. Nothing else is read about the rows: typing in a row does not
    /// hide the change, and a recalculation (it creates a run) takes the mark away.
    /// </para>
    /// <para>
    /// Two exceptions keep false marks few: an instance created after the change (the month was opened after it), and a sheet approved
    /// after the change (only a change after the approval counts: nobody could clear that mark).
    /// </para>
    /// <para>
    /// The formulas that read a registry that ever changed come first, as a small set behind a <c>TOP</c> barrier (a seek of each formula by
    /// its table scanned the index for every table: 24,000 pages for one document); then the tables of the month with the check of the run; the stored value is an <c>EXISTS</c> that stops
    /// at the first row (a seek on the key <c>PeriodKey, TableRowId</c> of <c>doc.CellValue</c>). It ends with the last condition: a <c>WHERE</c>
    /// is not to follow.
    /// </para>
    /// </remarks>
    public static string EditOnly(string where, string instanceHint = "") => $"""
        SELECT reads.DocumentId AS DocumentId, reads.PeriodKey AS PeriodKey, reads.TableDefId AS TableDefId, reads.TableInstanceId AS TableInstanceId,
               rd.Id AS RegistryDefId, rd.Code AS Code, rd.DataChangedAt AS ChangedAt
          FROM (SELECT DISTINCT TOP (2147483647)
                       ti.Id AS TableInstanceId, ti.DocumentId AS DocumentId, ti.PeriodKey AS PeriodKey, ti.TableDefId AS TableDefId,
                       ti.SheetCopyId AS SheetCopyId, ti.CreatedAt AS CreatedAt, fc.ColumnDefId AS ColumnDefId, tr0.RegistryDefId AS RegistryDefId
                  FROM (SELECT DISTINCT TOP (2147483647) f.Id AS FormulaId, f.TableDefId AS TableDefId, u.RegistryDefId AS RegistryDefId
                          FROM cfg.RegistryDef AS rg
                          JOIN cfg.RegistryUse AS u ON u.RegistryDefId = rg.Id AND u.SourceKind = 0
                          JOIN cfg.FormulaDef AS f WITH (INDEX(IX_FormulaDef_Table)) ON f.Id = u.SourceId AND f.IsDeleted = 0
                         WHERE rg.DataChangedAt IS NOT NULL) AS tr0
                  JOIN doc.TableInstance AS ti {instanceHint} ON ti.TableDefId = tr0.TableDefId
                  JOIN doc.Document AS d ON d.Id = ti.DocumentId
                  JOIN cfg.FormulaDef AS fc ON fc.Id = tr0.FormulaId
                 WHERE {where}
                   AND NOT EXISTS (SELECT 1
                                     FROM calc.CalculationRun AS r
                                    WHERE r.ProjectId = d.ProjectId
                                      AND r.PeriodKey = ti.PeriodKey
                                      AND r.Status = N'Current'
                      AND (r.DocumentId IS NULL OR r.DocumentId = d.Id))) AS reads
          JOIN cfg.RegistryDef AS rd ON rd.Id = reads.RegistryDefId
         WHERE reads.CreatedAt < rd.DataChangedAt
           AND EXISTS (SELECT 1
                         FROM doc.TableRow AS tr
                        WHERE tr.PeriodKey = reads.PeriodKey
                          AND tr.TableInstanceId = reads.TableInstanceId
                          AND tr.IsDeleted = 0
                          AND EXISTS (SELECT 1
                                        FROM doc.CellValue AS cv
                                       WHERE cv.PeriodKey = tr.PeriodKey
                                         AND cv.TableRowId = tr.Id
                                         AND cv.IsCalculated = 1
                                         AND (reads.ColumnDefId IS NULL OR cv.ColumnDefId = reads.ColumnDefId)))
           AND NOT EXISTS (SELECT 1
                             FROM cfg.TableDef AS ld
                             JOIN wf.ApprovalState AS st
                               ON st.DocumentId = reads.DocumentId AND st.SheetDefId = ld.SheetDefId AND st.PeriodKey = reads.PeriodKey
                              AND (st.SheetCopyId = reads.SheetCopyId OR (st.SheetCopyId IS NULL AND reads.SheetCopyId IS NULL))
                            WHERE ld.Id = reads.TableDefId
                              AND st.Status = 2
                              AND st.ApprovedAt >= rd.DataChangedAt)
        """;

    /// <summary>The newest current run of each document, its own or of the whole project.</summary>
    private static string NewestRuns(string documents, string period) => $"""
        (SELECT fr.DocumentId AS DocumentId, MAX(fr.RunId) AS RunId
                  FROM (SELECT dd.Id AS DocumentId, r1.Id AS RunId
                          FROM {documents}
                          JOIN calc.CalculationRun AS r1
                            ON r1.DocumentId = dd.Id AND r1.ProjectId = dd.ProjectId
                           AND r1.PeriodKey = {period} AND r1.Status = N'Current'
                        UNION ALL
                        SELECT dd.Id AS DocumentId, r1.Id AS RunId
                          FROM {documents}
                          JOIN calc.CalculationRun AS r1
                            ON r1.DocumentId IS NULL AND r1.ProjectId = dd.ProjectId
                           AND r1.PeriodKey = {period} AND r1.Status = N'Current') AS fr
                 GROUP BY fr.DocumentId)
        """;

    private const string TableReads = """
        (SELECT DISTINCT f.TableDefId AS TableDefId, u.RegistryDefId AS RegistryDefId
                          FROM cfg.RegistryUse AS u
                          JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
                         WHERE u.SourceKind = 0)
        """;
}
