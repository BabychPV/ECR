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
    /// <param name="hash">Join by hash: for the reader of the whole month that is composed into another query and has poor estimates.</param>
    public static string Branch(string documents, string period, bool hash = false) => $"""
        SELECT x.DocumentId AS DocumentId, rd.DataChangedAt AS At
          FROM {Changed(documents, period, ReadsOf(period, document: null), hash ? "INNER HASH JOIN" : "JOIN")}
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
               period, ReadsOf(period, document), "JOIN")}
          ORDER BY rd.Code
            FOR JSON PATH)
        """;

    private static string Changed(string documents, string period, string reads, string join) => $"""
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
                 GROUP BY fr.DocumentId) AS x
          JOIN calc.CalculationRun AS r ON r.Id = x.RunId
          {join} {reads} AS reads ON reads.DocumentId = x.DocumentId
          JOIN cfg.RegistryDef AS rd ON rd.Id = reads.RegistryDefId AND rd.DataChangedAt > {FullCalculation.SinceOrAssumed("r")}
        """;

    private static string ReadsOf(string period, string? document) => $"""
        (SELECT ti.DocumentId AS DocumentId, tr.RegistryDefId AS RegistryDefId
                  FROM (SELECT DISTINCT f.TableDefId AS TableDefId, u.RegistryDefId AS RegistryDefId
                          FROM cfg.RegistryUse AS u
                          JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
                         WHERE u.SourceKind = 0) AS tr
                  JOIN doc.TableInstance AS ti
                    ON ti.TableDefId = tr.TableDefId AND ti.PeriodKey = {period}{(document is null ? string.Empty : $" AND ti.DocumentId = {document}")}
                 GROUP BY ti.DocumentId, tr.RegistryDefId)
        """;
}
