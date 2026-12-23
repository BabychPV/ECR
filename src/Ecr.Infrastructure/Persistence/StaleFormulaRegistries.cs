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
    /// <summary>Lines "document, moment of the change" - a branch of the staleness queries.</summary>
    /// <param name="documents">Source with <c>dd.Id</c> and <c>dd.ProjectId</c>.</param>
    /// <param name="period">Period as it is written in the statement (a parameter).</param>
    /// <param name="hash">
    /// Join the registries by hash: for the reader of the whole month that is composed into another query and has poor estimates. ⛔ The hash
    /// key is the table, never the document: a caller that narrows the query to one document makes the document a constant, the hash join
    /// loses its only key and SQL Server refuses the whole statement (Msg 8622).
    /// </param>
    public static string Branch(string documents, string period, bool hash = false) => $"""
        SELECT x.DocumentId AS DocumentId, rd.DataChangedAt AS At
          FROM {Changed(documents, period, hash ? HashReadsOf(period) : ReadsOf(period, document: null))}
        """;

    /// <summary>
    /// The same lines for a set of documents that is not narrowed later: the map of a month (<paramref name="month"/>) or named documents.
    /// </summary>
    /// <param name="documents">As in <see cref="Branch"/>.</param>
    /// <param name="period">As in <see cref="Branch"/>.</param>
    /// <param name="month">All documents of the month: the registries come first, so that a table of the month is read once.</param>
    /// <remarks>
    /// ⛔ <c>TOP (2147483647)</c> cuts nothing, it is a barrier for the optimizer: the moment of a run is looked up once per document. Without
    /// it the run was looked up once per document and registry (a month of 202 documents: 9,900 pages of runs instead of 500).
    /// </remarks>
    public static string BranchOfSet(string documents, string period, bool month) => $"""
        SELECT x.DocumentId AS DocumentId, {(month ? "reads.At" : "rd.DataChangedAt")} AS At
          FROM (SELECT TOP (2147483647) n.DocumentId AS DocumentId, n.RunId AS RunId, r.StartedAt AS StartedAt,
                       {FullCalculation.SinceOrAssumed("r")} AS Since
                  FROM {NewestRuns(documents, period)} AS n
                  JOIN calc.CalculationRun AS r ON r.Id = n.RunId) AS x
          {(month
              ? ChangedReadsOf(period)
              : ReadsOf(period, document: null) + " JOIN cfg.RegistryDef AS rd ON rd.Id = reads.RegistryDefId AND rd.DataChangedAt > x.Since")}
           AND {NotCalculatedSince(month ? "reads.At" : "rd.DataChangedAt", "x", period)}
        """;

    /// <summary>
    /// The changed registries of one document as one value (JSON of <c>MethodologyStore.RegistryChangeRow</c>, at most 50): it is a column
    /// of a statement that runs anyway.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    public static string Json(string document, string period) => $"""
        (SELECT TOP (50) rd.Code AS Code, rd.DataChangedAt AS ChangedAt
           FROM {Changed(
               $"(SELECT d0.Id, d0.ProjectId FROM doc.Document AS d0 WHERE d0.Id = {document}) AS dd",
               period, ReadsOf(period, document))}
          ORDER BY rd.Code
            FOR JSON PATH)
        """;

    private static string Changed(string documents, string period, string reads) => $"""
        {NewestRuns(documents, period)} AS x
          JOIN calc.CalculationRun AS r ON r.Id = x.RunId
          {reads}
          JOIN cfg.RegistryDef AS rd ON rd.Id = reads.RegistryDefId AND rd.DataChangedAt > {FullCalculation.SinceOrAssumed("r")}
           AND {NotCalculatedSince("rd.DataChangedAt", "r", period)}
        """;

    /// <summary>
    /// Condition: the change is later than the run, or the run left out a sheet that reads the registry. Otherwise one approved sheet would
    /// keep the whole month out of date for ever, however often the others are calculated.
    /// </summary>
    /// <remarks>
    /// A run leaves out the sheets that are approved when it reads them (it is refused if one is approved later), and all but one if it is
    /// a run of one sheet. The approval at that time comes from the journal; the state alone does not know it once the sheet was
    /// returned and approved again, and an old state may have no journal.
    /// <para>⛔ <c>CASE</c>, not <c>OR</c>: the tables are read only for a change between the moment of the month and the start of its run.</para>
    /// </remarks>
    /// <param name="at">Moment of the change.</param>
    /// <param name="run">Source with <c>StartedAt</c> of the run; <c>x</c> has its id and the document, <c>reads</c> the registry.</param>
    /// <param name="period">Period as it is written in the statement.</param>
    private static string NotCalculatedSince(string at, string run, string period) => $"""
        CASE WHEN {at} > {run}.StartedAt THEN 1
             WHEN EXISTS (SELECT 1
                            FROM calc.CalculationRun AS lr
                            JOIN doc.TableInstance AS lt ON lt.DocumentId = x.DocumentId AND lt.PeriodKey = {period}
                            JOIN cfg.TableDef AS ld ON ld.Id = lt.TableDefId
                            LEFT JOIN wf.ApprovalState AS st
                              ON st.DocumentId = lt.DocumentId AND st.SheetDefId = ld.SheetDefId AND st.PeriodKey = lt.PeriodKey
                             AND (st.SheetCopyId = lt.SheetCopyId OR (st.SheetCopyId IS NULL AND lt.SheetCopyId IS NULL))
                           WHERE lr.Id = x.RunId
                             AND EXISTS (SELECT 1
                                           FROM cfg.FormulaDef AS lf
                                           JOIN cfg.RegistryUse AS lu
                                             ON lu.SourceKind = 0 AND lu.SourceId = lf.Id AND lu.RegistryDefId = reads.RegistryDefId
                                          WHERE lf.TableDefId = lt.TableDefId AND lf.IsDeleted = 0)
                             AND ({FullCalculation.SinceOfSheet("lr", "ld.SheetDefId")} IS NULL
                                  OR (st.ApprovedAt <= COALESCE(lr.FinishedAt, lr.StartedAt)
                                      AND (st.Status = 2 OR st.ReopenedAt > lr.StartedAt))
                                  OR (SELECT TOP (1) ev.ToStatus
                                        FROM wf.ApprovalEvent AS ev
                                       WHERE ev.DocumentId = lt.DocumentId AND ev.PeriodKey = lt.PeriodKey AND ev.SheetDefId = ld.SheetDefId
                                         AND (ev.SheetCopyId = lt.SheetCopyId OR (ev.SheetCopyId IS NULL AND lt.SheetCopyId IS NULL))
                                         AND ev.At <= COALESCE(lr.FinishedAt, lr.StartedAt)
                                       ORDER BY ev.At DESC, ev.Id DESC) = 2)) THEN 1
             ELSE 0 END = 1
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

    /// <summary>The registries of a month with the moment of their change, only if it is after the run.</summary>
    private static string ChangedReadsOf(string period) => $"""
        JOIN (SELECT ti.DocumentId AS DocumentId, tr.RegistryDefId AS RegistryDefId, tr.At AS At
                  FROM (SELECT reads.TableDefId AS TableDefId, reads.RegistryDefId AS RegistryDefId, rd.DataChangedAt AS At
                          FROM {TableReads} AS reads
                          JOIN cfg.RegistryDef AS rd ON rd.Id = reads.RegistryDefId
                         WHERE rd.DataChangedAt IS NOT NULL) AS tr
                  JOIN doc.TableInstance AS ti ON ti.TableDefId = tr.TableDefId AND ti.PeriodKey = {period}
                 GROUP BY ti.DocumentId, tr.RegistryDefId, tr.At) AS reads ON reads.DocumentId = x.DocumentId AND reads.At > x.Since
        """;

    /// <summary>Joins <c>reads</c> to <c>x</c>: one line per document and registry.</summary>
    private static string ReadsOf(string period, string? document) => $"""
        JOIN (SELECT ti.DocumentId AS DocumentId, tr.RegistryDefId AS RegistryDefId
                  FROM {TableReads} AS tr
                  JOIN doc.TableInstance AS ti
                    ON ti.TableDefId = tr.TableDefId AND ti.PeriodKey = {period}{(document is null ? string.Empty : $" AND ti.DocumentId = {document}")}
                 GROUP BY ti.DocumentId, tr.RegistryDefId) AS reads ON reads.DocumentId = x.DocumentId
        """;

    /// <summary>The same registries by hash; a registry read in two tables gives two lines, the callers take the earliest moment.</summary>
    private static string HashReadsOf(string period) => $"""
        JOIN doc.TableInstance AS ti ON ti.DocumentId = x.DocumentId AND ti.PeriodKey = {period}
          INNER HASH JOIN {TableReads} AS reads ON reads.TableDefId = ti.TableDefId
        """;

    private const string TableReads = """
        (SELECT DISTINCT f.TableDefId AS TableDefId, u.RegistryDefId AS RegistryDefId
                          FROM cfg.RegistryUse AS u
                          JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
                         WHERE u.SourceKind = 0)
        """;
}
