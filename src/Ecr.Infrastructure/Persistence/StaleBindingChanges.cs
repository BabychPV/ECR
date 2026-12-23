using Ecr.Application.Calculations;
using Ecr.Domain.Enums;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-binding-change-marks-months, fx-row-filter-change-marks-months: the part of "out of date" that comes from a change of a calculation
/// binding or of the row activity filter of a methodology. One text for all readers: the list, the card, the map of a month and the results
/// panels.
/// </summary>
/// <remarks>
/// <para>
/// A binding decides which result of a methodology a column shows. The grid reads it live, so after a change every calculated month that is
/// not approved shows other numbers than the calculation gave, open or closed. The month is out of date until it is calculated again.
/// </para>
/// <para>
/// A changed filter lets other rows into the next calculation. It reaches the tables of the active bindings of the methodology, and only in
/// the months whose version in force is of the <c>Formulas</c> engine: a script chooses its rows itself.
/// </para>
/// <para>
/// ⛔ A change made after the approval does not mark the approved sheet (owner's rule): the save refuses a change that would alter approved
/// numbers (<c>ApprovedBindingNumbers</c>), and what it lets through alters none of them. When the sheet returns to work, the
/// present binding applies to it and the month is marked: the moment is compared with the approval, see <see cref="CalculatedAsOf"/>.
/// Results of methodologies belong to the original sheet, so the state of a copy says nothing here.
/// </para>
/// <para>
/// ⛔ The run is not looked for by its results: a new binding has none yet. A month without a current run was never calculated and has no
/// line. A month with values saved when the year was archived shows the saved bindings, so it has no line either.
/// </para>
/// <para>
/// ⛔ The text starts from the changes: there are few, and without any nothing else is read, also in the reader whose hash join fixes the
/// order of the joins of the whole statement. They are grouped by table and methodology before any document is read, and the moment since
/// when the numbers hold is computed once for a sheet: joined one by one, 10,000 changes of one table and 200 documents took 55 seconds.
/// The change itself is found for all sheets at once: the sheets and the changes go into one list ordered by time, and a window function hands
/// every sheet the change next to it. Looked up sheet by sheet, the server kept the changes in a work table and read it again for each
/// document: 10,000 changes and 200 documents were 2.4 million pages. The runs of the document and of its project are read separately (<c>UNION ALL</c>): with one
/// condition "own or of the project" the whole month becomes documents × runs.
/// </para>
/// </remarks>
internal static class StaleBindingChanges
{
    private static readonly string Marking = MarkingOf(CalculationBindingChange.BindingEntityType);

    private static readonly string FilterMarking = MarkingOf(CalculationBindingChange.RowFilterEntityType);

    /// <summary>How many changes mark months: a part of the fingerprint of the cached map (another process has no epoch).</summary>
    public static string Count { get; } = 
        $"(SELECT COUNT_BIG(*) FROM aud.StructureChange AS sc WHERE ({Marking}) OR {FilterMarking})";

    /// <summary>One operation list for both types: a record of a change that reached no calculated month is not even read here.</summary>
    private static string MarkingOf(string entityType)
        => $"sc.EntityType = N'{entityType}' AND sc.Operation IN ({string.Join(", ", CalculationBindingChange.MarkingMonths.Select(o => $"N'{o}'"))})";

    /// <summary>
    /// ⛔ The only place that decides since when the numbers of a SHEET in a month hold: a binding changed later makes the month out of date.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A run does not calculate approved sheets, so a sheet that was approved when the run started has its numbers from before the approval.
    /// A run of the whole document or of this very sheet (<see cref="FullCalculation.SinceOfSheet"/>) calculated the sheet when it started;
    /// the older moment of the results it took over (<c>InputsAsOfUtc</c>) belongs to other sheets. Any other run: the older moment.
    /// </para>
    /// <para>
    /// A run of ANOTHER sheet that took over nothing (this sheet has no results yet) says nothing about this sheet: the last earlier run of
    /// the month that does say something decides, and without one the sheet was never calculated. A run without a recorded scope (of a whole
    /// project, of a reader, from before the scope was recorded) counts from its start: otherwise its month would never lose the mark.
    /// </para>
    /// </remarks>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>.</param>
    /// <param name="sheet">Alias of <c>wf.ApprovalState</c> of the original sheet; the line may be absent.</param>
    /// <param name="sheetDefId">Sheet as it is written in the statement.</param>
    private static string CalculatedAsOf(string run, string sheet, string sheetDefId)
        => VouchedSince(run, sheet, sheetDefId, $"""
            COALESCE((SELECT MAX(e.At)
                        FROM ({EarlierRuns(run, sheet, sheetDefId, $"er.DocumentId = {run}.DocumentId")}
                              UNION ALL
                              {EarlierRuns(run, sheet, sheetDefId, "er.DocumentId IS NULL")}) AS e), CAST('19000101' AS datetime2(3)))
            """);

    /// <summary>
    /// What the earlier runs of the month say. ⛔ Runs of the document and of the project are read separately, like the current ones: no index
    /// holds the superseded runs of a document, and only an equality lets SQL Server read them once for all documents.
    /// </summary>
    private static string EarlierRuns(string run, string sheet, string sheetDefId, string owner) => $"""
        SELECT {VouchedSince("er", sheet, sheetDefId, "NULL")} AS At
          FROM calc.CalculationRun AS er
         WHERE er.ProjectId = {run}.ProjectId AND er.PeriodKey = {run}.PeriodKey AND er.Id < {run}.Id
           AND er.Status IN (N'Current', N'Superseded') AND {owner}
        """;

    /// <summary>What one run says about the sheet; <paramref name="ofAnother"/> - the value for a run of another sheet that names no moment.</summary>
    private static string VouchedSince(string run, string sheet, string sheetDefId, string ofAnother) => $"""
        CASE WHEN {sheet}.ApprovedAt < {run}.StartedAt AND ({sheet}.Status = 2 OR {sheet}.ReopenedAt > {run}.StartedAt)
             THEN {sheet}.ApprovedAt
             WHEN {run}.InputsAsOfUtc IS NULL AND {FullCalculation.IsOfAnotherSheet(run, sheetDefId)}
             THEN {ofAnother}
             ELSE COALESCE({FullCalculation.SinceOfSheet(run, sheetDefId)}, {run}.InputsAsOfUtc, {run}.StartedAt) END
        """;

    /// <summary>Condition: the month has no values saved when the year was archived.</summary>
    /// <param name="period">Period as it is written in the statement.</param>
    public static string NoSnapshot(string period)
        => $"NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS snap WHERE snap.PeriodKey = {period})";

    /// <summary>The marking changes with the tables they reach: one line for a change and a binding.</summary>
    private static string Changes { get; } = $"""
        (SELECT b.TableDefId, b.MethodologyId, sc.ChangedAt, 0 AS ByFilter
           FROM aud.StructureChange AS sc
           JOIN cfg.CalculationBinding AS b ON b.Id = sc.EntityId
          WHERE {Marking}
         UNION ALL
         SELECT b.TableDefId, b.MethodologyId, sc.ChangedAt, 1 AS ByFilter
           FROM aud.StructureChange AS sc
           JOIN cfg.CalculationBinding AS b ON b.MethodologyId = sc.EntityId AND b.IsActive = 1
          WHERE {FilterMarking})
        """;

    /// <summary>
    /// Lines "document, moment of the change" - a branch of the staleness queries: one change for a sheet and a methodology. Ends with a
    /// condition, an <c>AND</c> may follow.
    /// </summary>
    /// <remarks>
    /// A sheet stands in the list where its search begins: at the moment since when its numbers hold (the first change is next, the list runs
    /// back in time) or at its approval, for a sheet that is not approved at the end of time (the last change is next, the list runs forward).
    /// At the same moment the sheet comes before the change, so a change of that very moment is not taken.
    /// </remarks>
    /// <param name="documents">Source with <c>dd.Id</c> and <c>dd.ProjectId</c>.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    /// <param name="last"><c>false</c> - the first change that made the sheet out of date, <c>true</c> - the last one.</param>
    public static string Branch(string documents, string period, bool last = false) => $"""
        SELECT w.DocumentId AS DocumentId, w.ChangedAt AS At
          FROM (SELECT u.DocumentId AS DocumentId, u.SinceAt AS SinceAt, u.HiddenFrom AS HiddenFrom,
                       {(last ? "MAX" : "MIN")}(u.ChangedAt) OVER (PARTITION BY u.TableDefId, u.MethodologyId, u.ByFilter
                                               ORDER BY u.At {(last ? "ASC" : "DESC")}, u.IsChange ASC ROWS UNBOUNDED PRECEDING) AS ChangedAt
                  FROM (
        SELECT x.DocumentId AS DocumentId, ch.TableDefId AS TableDefId, ch.MethodologyId AS MethodologyId, ch.ByFilter AS ByFilter,
               since.At AS SinceAt, hidden.At AS HiddenFrom,
               {(last ? "COALESCE(hidden.At, CAST('99991231' AS datetime2(3)))" : "since.At")} AS At,
               0 AS IsChange, CAST(NULL AS datetime2(3)) AS ChangedAt
          FROM (SELECT g.TableDefId AS TableDefId, g.MethodologyId AS MethodologyId, g.LastAt AS LastAt, g.ByFilter AS ByFilter,
                       td.SheetDefId AS SheetDefId, tv.WorkflowMode AS WorkflowMode
                  FROM (SELECT s.TableDefId, s.MethodologyId, s.ByFilter, MAX(s.ChangedAt) AS LastAt
                          FROM {Changes} AS s
                         WHERE {NoSnapshot(period)}
                         GROUP BY s.TableDefId, s.MethodologyId, s.ByFilter) AS g
                  JOIN cfg.TableDef AS td ON td.Id = g.TableDefId
                  JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                  JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId) AS ch
          JOIN doc.TableInstance AS ti
            ON ti.TableDefId = ch.TableDefId
           AND ti.PeriodKey IN ({string.Join(", ", Enumerable.Range(1, 12).Select(m => $"{period} / 100 * 100 + {m}"))})
          JOIN (SELECT fr.DocumentId AS DocumentId, MAX(fr.RunId) AS RunId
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
                 GROUP BY fr.DocumentId) AS x ON x.DocumentId = ti.DocumentId
          LEFT JOIN wf.ApprovalState AS st
            ON st.DocumentId = x.DocumentId AND st.SheetDefId = ch.SheetDefId AND st.PeriodKey = {period}
           AND st.SheetCopyId IS NULL AND ch.WorkflowMode = 0
          JOIN calc.CalculationRun AS r ON r.Id = x.RunId
         CROSS APPLY (SELECT {CalculatedAsOf("r", "st", "ch.SheetDefId")} AS At) AS since
          JOIN doc.Period AS pe ON pe.ProjectId = r.ProjectId AND pe.PeriodKey = {period} AND ch.LastAt > since.At
         CROSS APPLY (SELECT CASE WHEN st.Status = 2 THEN COALESCE(st.ApprovedAt, CAST('19000101' AS datetime2(3))) END AS At) AS hidden
          JOIN calc.MethodologyVersion AS v
            ON v.MethodologyId = ch.MethodologyId AND v.Status IN (1, 2) AND v.EffectiveFrom <= pe.PeriodEnd
           AND (ch.ByFilter = 0
                OR (v.Engine = {(int)MethodologyEngine.Formulas}
                    AND NOT EXISTS (SELECT 1 FROM calc.MethodologyVersion AS nv
                                     WHERE nv.MethodologyId = v.MethodologyId AND nv.Status IN (1, 2)
                                       AND nv.EffectiveFrom > v.EffectiveFrom AND nv.EffectiveFrom <= pe.PeriodEnd)))
        UNION ALL
        SELECT NULL, m.TableDefId, m.MethodologyId, m.ByFilter, NULL, NULL, m.ChangedAt, 1, m.ChangedAt
          FROM {Changes} AS m
         WHERE {NoSnapshot(period)}) AS u) AS w
         WHERE w.DocumentId IS NOT NULL AND w.ChangedAt > w.SinceAt AND (w.HiddenFrom IS NULL OR w.ChangedAt < w.HiddenFrom)
        """;

    /// <summary>The newest such change of one document as one value: it is a column of a statement that runs anyway.</summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    public static string Moment(string document, string period) => $"""
        (SELECT MAX(bc.At) FROM (
        {Branch($"(SELECT d0.Id, d0.ProjectId FROM doc.Document AS d0 WHERE d0.Id = {document}) AS dd", period, last: true)}) AS bc)
        """;
}
