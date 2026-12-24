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
/// present binding applies to it and the month is marked: the moment is compared with the approval, see <see cref="VouchedSince"/>.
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
/// document: 10,000 changes and 200 documents were 2.4 million pages.
/// </para>
/// <para>
/// The runs of the document and of its project are read separately (<c>UNION ALL</c>): with one condition "own or of the project" the whole
/// month becomes documents × runs.
/// </para>
/// <para>
/// ⛔ The hash join of the earlier runs has two jobs. It reads them once for all sheets, and, like the one of the list, it fixes the order
/// of the joins as they are written, so the changes stay first: with a plan made for a small month the server read all of them, and all runs
/// of the project, again for every document. Without a sheet to compare the earlier runs are not read at all.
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
    /// The runs of the month of the projects where some current run calculated one sheet only and names no moment of the other numbers: just
    /// then an earlier run decides, see <see cref="VouchedSince"/>. <c>OwnerId</c> is the document of the run, -1 - a run of the whole project.
    /// </summary>
    private static string EarlierRuns(string documents, string period) => $"""
        (SELECT er.Id AS Id, er.ProjectId AS ProjectId, COALESCE(er.DocumentId, CAST(-1 AS bigint)) AS OwnerId, er.StartedAt AS StartedAt,
                er.InputsAsOfUtc AS InputsAsOfUtc, er.ModulesProfileJson AS ModulesProfileJson
           FROM (SELECT DISTINCT dd.ProjectId AS ProjectId FROM {documents}) AS pr
           JOIN calc.CalculationRun AS er WITH (FORCESEEK(IX_CalculationRun_Project_FinishedAt (ProjectId)))
             ON er.ProjectId = pr.ProjectId AND er.PeriodKey = {period} AND er.Status IN (N'Current', N'Superseded')
          WHERE EXISTS (SELECT 1
                          FROM calc.CalculationRun AS cur
                         WHERE cur.ProjectId = pr.ProjectId AND cur.PeriodKey = {period} AND cur.Status = N'Current'
                           AND cur.InputsAsOfUtc IS NULL AND {FullCalculation.IsOfOneSheet("cur")}))
        """;

    /// <summary>
    /// ⛔ The only place that decides since when the numbers of a SHEET in a month hold: a binding changed later makes the month out of date.
    /// <c>NULL</c> - the run says nothing about this sheet.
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
    private static string VouchedSince(string run, string sheet, string sheetDefId) => $"""
        CASE WHEN {sheet}.ApprovedAt < {run}.StartedAt AND ({sheet}.Status = 2 OR {sheet}.ReopenedAt > {run}.StartedAt)
             THEN {sheet}.ApprovedAt
             WHEN {run}.InputsAsOfUtc IS NULL AND {FullCalculation.IsOfAnotherSheet(run, sheetDefId)}
             THEN NULL
             ELSE COALESCE({FullCalculation.SinceOfSheet(run, sheetDefId)}, {run}.InputsAsOfUtc, {run}.StartedAt) END
        """;

    /// <summary>Condition: the month has no values saved when the year was archived.</summary>
    /// <param name="period">Period as it is written in the statement.</param>
    public static string NoSnapshot(string period)
        => $"NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS snap WHERE snap.PeriodKey = {period})";

    /// <summary>
    /// The marking records of one type: <c>EntityId</c>, <c>ChangedAt</c>. ⛔ No index has both the entity and the operation, and a look into
    /// the table for every record costs three pages; two narrow indexes joined by the key of the table cost a hundred records a page.
    /// </summary>
    private static string MarksOf(string entityType) => $"""
        (SELECT en.EntityId AS EntityId, en.ChangedAt AS ChangedAt
           FROM aud.StructureChange AS sc WITH (FORCESEEK(IX_StructureChange_Recalc (EntityType, Operation)))
          INNER HASH JOIN aud.StructureChange AS en WITH (FORCESEEK(IX_StructureChange_Entity (EntityType)))
             ON en.Id = sc.Id AND en.ChangedAt = sc.ChangedAt
          WHERE {MarkingOf(entityType)} AND en.EntityType = N'{entityType}')
        """;

    private static readonly string BindingMarks = MarksOf(CalculationBindingChange.BindingEntityType);

    private static readonly string FilterMarks = MarksOf(CalculationBindingChange.RowFilterEntityType);

    /// <summary>
    /// The last change for a table and a methodology. ⛔ No index of the bindings starts with the methodology: they are read once (the hash
    /// join), not once per changed filter.
    /// </summary>
    private static readonly string LastChanges = $"""
        (SELECT b.TableDefId AS TableDefId, b.MethodologyId AS MethodologyId, 0 AS ByFilter, MAX(l.LastAt) AS LastAt
           FROM (SELECT mk.EntityId AS EntityId, MAX(mk.ChangedAt) AS LastAt FROM {BindingMarks} AS mk GROUP BY mk.EntityId) AS l
           JOIN cfg.CalculationBinding AS b ON b.Id = l.EntityId
          GROUP BY b.TableDefId, b.MethodologyId
         UNION ALL
         SELECT b.TableDefId, b.MethodologyId, 1, MAX(l.LastAt)
           FROM (SELECT mk.EntityId AS EntityId, MAX(mk.ChangedAt) AS LastAt FROM {FilterMarks} AS mk GROUP BY mk.EntityId) AS l
          INNER HASH JOIN cfg.CalculationBinding AS b ON b.MethodologyId = l.EntityId AND b.IsActive = 1
          GROUP BY b.TableDefId, b.MethodologyId)
        """;

    /// <summary>All marking changes; a changed filter is the same for every table of the methodology, so its table is 0.</summary>
    private static readonly string AllChanges = $"""
        (SELECT b.TableDefId AS TableId, b.MethodologyId AS MethodologyId, 0 AS ByFilter, mk.ChangedAt AS ChangedAt
           FROM {BindingMarks} AS mk
          INNER HASH JOIN cfg.CalculationBinding AS b ON b.Id = mk.EntityId
         UNION ALL
         SELECT 0, mk.EntityId, 1, mk.ChangedAt
           FROM {FilterMarks} AS mk)
        """;

    /// <summary>
    /// <c>ti</c>: which documents have the changed tables in the year of the month.
    /// </summary>
    /// <remarks>
    /// ⛔ No index of the instances starts with the table, so from the changes alone the server reads the instances of ALL documents of the
    /// year. For the list and the map that is one reading for all answers. A question about a known document must not pay it: the instances
    /// of the document are read by its key, once, whatever number of tables changed.
    /// </remarks>
    private static string Instances(string documents, string period, bool known) => known
        ? $"""
          INNER HASH JOIN (SELECT DISTINCT i.DocumentId AS DocumentId, i.TableDefId AS TableDefId
                             FROM {documents}
                            CROSS JOIN (VALUES {string.Join(", ", Enumerable.Range(1, 12).Select(m => $"({m})"))}) AS mo (N)
                            INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                               ON i.PeriodKey = {period} / 100 * 100 + mo.N AND i.DocumentId = dd.Id) AS ti
                    ON ti.TableDefId = ch.TableDefId
          """
        : $"""
          JOIN doc.TableInstance AS ti
            ON ti.TableDefId = ch.TableDefId
           AND ti.PeriodKey IN ({string.Join(", ", Enumerable.Range(1, 12).Select(m => $"{period} / 100 * 100 + {m}"))})
          """;

    /// <summary>
    /// The sheets with a changed binding or filter after the moment since when their numbers hold: <c>TableId</c> (0 for a filter, as in
    /// <see cref="AllChanges"/>), <c>LastAt</c> - the last change, <c>SinceAt</c>, <c>HiddenFrom</c> - the approval that hides a later change.
    /// </summary>
    /// <param name="documents">Source with <c>dd.Id</c> and <c>dd.ProjectId</c>.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    /// <param name="known">The source is one document or a short list, see <see cref="Instances"/>.</param>
    private static string Sheets(string documents, string period, bool known) => $"""
        (SELECT d.DocumentId AS DocumentId, CASE WHEN d.ByFilter = 1 THEN 0 ELSE d.TableDefId END AS TableId, d.MethodologyId AS MethodologyId,
                d.ByFilter AS ByFilter, d.LastAt AS LastAt, d.SinceAt AS SinceAt, d.HiddenFrom AS HiddenFrom
          FROM (
        SELECT n.DocumentId, n.TableDefId, n.MethodologyId, n.ByFilter, n.LastAt, n.PeriodEnd, n.HiddenFrom,
               COALESCE(n.OwnAt, MAX({VouchedSince("er", "n", "n.SheetDefId")}), CAST('19000101' AS datetime2(3))) AS SinceAt
          FROM (
        SELECT x.DocumentId, ch.TableDefId, ch.MethodologyId, ch.ByFilter, ch.LastAt, ch.SheetDefId, pe.PeriodEnd,
               st.Status, st.ApprovedAt, st.ReopenedAt, r.Id AS RunId, r.ProjectId, r.DocumentId AS RunDocumentId, own.At AS OwnAt,
               CASE WHEN st.Status = 2 THEN COALESCE(st.ApprovedAt, CAST('19000101' AS datetime2(3))) END AS HiddenFrom
          FROM (SELECT g.TableDefId AS TableDefId, g.MethodologyId AS MethodologyId, g.LastAt AS LastAt, g.ByFilter AS ByFilter,
                       td.SheetDefId AS SheetDefId, tv.WorkflowMode AS WorkflowMode
                  FROM {LastChanges} AS g
                  JOIN cfg.TableDef AS td ON td.Id = g.TableDefId
                  JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                  JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                 WHERE {NoSnapshot(period)}) AS ch
          {Instances(documents, period, known)}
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
         CROSS APPLY (SELECT {VouchedSince("r", "st", "ch.SheetDefId")} AS At) AS own
          JOIN doc.Period AS pe
            ON pe.ProjectId = r.ProjectId AND pe.PeriodKey = {period} AND (own.At IS NULL OR ch.LastAt > own.At)) AS n
          JOIN (VALUES (0), (1)) AS k (OfDocument) ON k.OfDocument = 0 OR n.OwnAt IS NULL
          LEFT HASH JOIN {EarlierRuns(documents, period)} AS er
            ON er.ProjectId = n.ProjectId AND er.OwnerId = CASE WHEN k.OfDocument = 1 THEN n.RunDocumentId ELSE -1 END
           AND er.Id < n.RunId AND n.OwnAt IS NULL
         GROUP BY n.DocumentId, n.TableDefId, n.MethodologyId, n.ByFilter, n.LastAt, n.PeriodEnd, n.HiddenFrom, n.OwnAt) AS d
          JOIN calc.MethodologyVersion AS v
            ON v.MethodologyId = d.MethodologyId AND v.Status IN (1, 2) AND v.EffectiveFrom <= d.PeriodEnd AND d.LastAt > d.SinceAt
           AND (d.ByFilter = 0
                OR (v.Engine = {(int)MethodologyEngine.Formulas}
                    AND NOT EXISTS (SELECT 1 FROM calc.MethodologyVersion AS nv
                                     WHERE nv.MethodologyId = v.MethodologyId AND nv.Status IN (1, 2)
                                       AND nv.EffectiveFrom > v.EffectiveFrom AND nv.EffectiveFrom <= d.PeriodEnd))))
        """;

    /// <summary>
    /// Lines "document, the first change that made it out of date" - a branch of the staleness queries: one line for a sheet and a
    /// methodology. Ends with a condition, an <c>AND</c> may follow.
    /// </summary>
    /// <remarks>
    /// The sheets and the changes stand in one list that runs back in time; a sheet stands at the moment since when its numbers hold, and the
    /// change just before it in the list is the first one after that moment. At the same moment the sheet comes first, so a change of that
    /// very moment is not taken. An approval hides the changes from its moment on: if it hides the first one, it hides all.
    /// </remarks>
    /// <param name="documents">Source with <c>dd.Id</c> and <c>dd.ProjectId</c>.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    /// <param name="known">The source is one document or a short list: their instances are read by key, not those of the whole year.</param>
    public static string Branch(string documents, string period, bool known) => $"""
        SELECT w.DocumentId AS DocumentId, w.ChangedAt AS At
          FROM (SELECT u.DocumentId AS DocumentId, u.HiddenFrom AS HiddenFrom,
                       MIN(u.ChangedAt) OVER (PARTITION BY u.TableId, u.MethodologyId, u.ByFilter
                                              ORDER BY u.At DESC, u.IsChange ASC ROWS UNBOUNDED PRECEDING) AS ChangedAt
                  FROM (SELECT s.DocumentId AS DocumentId, s.TableId AS TableId, s.MethodologyId AS MethodologyId, s.ByFilter AS ByFilter,
                               s.HiddenFrom AS HiddenFrom, s.SinceAt AS At, 0 AS IsChange, CAST(NULL AS datetime2(3)) AS ChangedAt
                          FROM {Sheets(documents, period, known)} AS s
                        UNION ALL
                        SELECT NULL, m.TableId, m.MethodologyId, m.ByFilter, NULL, m.ChangedAt, 1, m.ChangedAt
                          FROM {AllChanges} AS m) AS u) AS w
         WHERE w.DocumentId IS NOT NULL AND w.ChangedAt IS NOT NULL AND (w.HiddenFrom IS NULL OR w.ChangedAt < w.HiddenFrom)
        """;

    /// <summary>The last such change of one document as one value: it is a column of a statement that runs anyway.</summary>
    /// <remarks>
    /// The last change of a table is known already, unless the approval hides it: only then the changes are read, by a hash join, so once and
    /// not at all without a sheet. One document has one line for a table and a methodology, so a change meets one sheet. A month without a
    /// current run reads no changes at all: the panels of a year ask for twelve months.
    /// </remarks>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    public static string Moment(string document, string period) => $"""
        (SELECT CASE WHEN EXISTS (SELECT 1
                                    FROM doc.Document AS d1
                                    JOIN calc.CalculationRun AS r0
                                      ON r0.ProjectId = d1.ProjectId AND r0.PeriodKey = {period} AND r0.Status = N'Current'
                                     AND (r0.DocumentId IS NULL OR r0.DocumentId = d1.Id)
                                   WHERE d1.Id = {document})
                     THEN (SELECT MAX(CASE WHEN s.HiddenFrom <= s.LastAt THEN m.ChangedAt ELSE s.LastAt END)
                             FROM {Sheets($"(SELECT d0.Id, d0.ProjectId FROM doc.Document AS d0 WHERE d0.Id = {document}) AS dd", period, known: true)} AS s
                             LEFT HASH JOIN {AllChanges} AS m
                               ON m.TableId = s.TableId AND m.MethodologyId = s.MethodologyId AND m.ByFilter = s.ByFilter
                              AND s.HiddenFrom <= s.LastAt AND m.ChangedAt > s.SinceAt AND m.ChangedAt < s.HiddenFrom)
                END)
        """;
}
