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
          FROM (SELECT TOP (2147483647) n.DocumentId AS DocumentId, {FullCalculation.SinceOrAssumed("r")} AS Since
                  FROM {NewestRuns(documents, period)} AS n
                  JOIN calc.CalculationRun AS r ON r.Id = n.RunId) AS x
          {(month
              ? ChangedReadsOf(period)
              : ReadsOf(period, document: null) + " JOIN cfg.RegistryDef AS rd ON rd.Id = reads.RegistryDefId AND rd.DataChangedAt > x.Since")}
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
