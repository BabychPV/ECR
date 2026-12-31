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
    /// <summary>
    /// The origins of the entries that count without a run: a registry changed (<c>RegistryMonthMarks</c>), a job of formulas was lost
    /// (<c>ReaderMonthMarks</c>), the header of the document or the name of a sheet changed. A list for <c>IN (…)</c>.
    /// </summary>
    public const string RunlessOrigins =
        $"N'{Application.Documents.CellChangeOrigins.RegistryChanged}', N'{Application.Documents.CellChangeOrigins.FormulasNotWorkedOut}', "
        + $"N'{Application.Documents.CellChangeOrigins.HeaderChanged}', N'{Application.Documents.CellChangeOrigins.SheetNameChanged}'";

    /// <summary>
    /// Lines "document, moment of the change" of the months WITHOUT a run that were marked by an entry of <c>aud.RowChange</c>
    /// (<see cref="RunlessOrigins"/>) and that no run has calculated since. A seek on the document and the month: the
    /// answer is stored when it happens, nothing is worked out here. It ends with a join: a <c>WHERE</c> may follow.
    /// An entry of these origins is always the row-less one, so only columns of <c>IX_RowChange_Document</c> are filtered: a filter on
    /// <c>TableRowId</c> or <c>Action</c> made the card read the whole journal.
    /// </summary>
    /// <param name="documents">A few named documents: source with <c>dd.Id</c> and <c>dd.ProjectId</c>. For a month see <see cref="RunlessOfMonth"/>.</param>
    /// <param name="period">Period as it is written in the statement.</param>
    public static string Runless(string documents, string period) => $"""
        SELECT dd.Id AS DocumentId, m.ChangedAt AS At
          FROM {documents}
          JOIN aud.RowChange AS m
            ON m.DocumentId = dd.Id AND m.PeriodKey = {period} AND m.Origin IN ({RunlessOrigins})
           AND {NoRunSince("m", "dd.ProjectId", "dd.Id", period)}
        """;

    /// <summary>
    /// The same lines for all documents of the month: its map and the list. It ends with a condition: an <c>AND</c> may follow.
    /// </summary>
    /// <remarks>
    /// The documents come from the projects that have the month (<c>doc.Period</c>, the months the job goes through), and the marks are
    /// sought for each of them. ⛔ Not from <c>doc.Document</c>: the hash join of <see cref="BranchOfMonth"/> fixes the order of the joins of
    /// the whole statement as it is written, so every document of every project and year was read first (80,000 documents beside a month
    /// of 400), and only the way the journal was read hung on the statistics. The <c>TOP</c> cuts nothing: each step stays apart and is
    /// taken for one row of the step before it, however many rows the statistics promise.
    /// ⛔ The index of the journal is named with its key: the <c>TOP</c> alone does not ask for a seek. The server read the whole journal
    /// into a spool and sought there (80,228 rows and 227,638 pages for a month of 421 documents; with the seek 220 rows, 3,795 pages).
    /// <see cref="Runless"/> does not ask for the month of the project. They agree: a month a document has tables in cannot be removed
    /// (<c>ProjectDeletionStoreTests</c>).
    /// </remarks>
    /// <param name="period">Period as it is written in the statement (a parameter).</param>
    public static string RunlessOfMonth(string period) => $"""
        SELECT dm.DocumentId AS DocumentId, m.ChangedAt AS At
          FROM (SELECT TOP (2147483647) p0.ProjectId AS ProjectId FROM doc.Period AS p0 WHERE p0.PeriodKey = {period}) AS pm
         CROSS APPLY (SELECT TOP (2147483647) d0.Id AS DocumentId FROM doc.Document AS d0 WHERE d0.ProjectId = pm.ProjectId) AS dm
         CROSS APPLY (SELECT TOP (2147483647) m.ChangedAt AS ChangedAt
                        FROM aud.RowChange AS m WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey)))
                       WHERE m.DocumentId = dm.DocumentId AND m.PeriodKey = {period}
                         AND m.Origin IN ({RunlessOrigins})) AS m
         WHERE {NoRunSince("m", "pm.ProjectId", "dm.DocumentId", period)}
        """;

    /// <summary>The condition "no run of the document (or of its project) in the month started after the entry <paramref name="entry"/>".</summary>
    /// <param name="entry">Alias of the entry of <c>aud.RowChange</c>.</param>
    /// <param name="project">SQL of the project of the document.</param>
    /// <param name="document">SQL of the document.</param>
    /// <param name="period">SQL of the month.</param>
    /// <remarks>
    /// ⛔ F423: a value with <c>TOP (1)</c>, not <c>NOT EXISTS</c>. The server makes a join of <c>NOT EXISTS</c>, also with a <c>TOP</c> in it, and read every
    /// run ever made, once for each map of a month, also when the month had no entry at all. A <c>TOP</c> value is asked for each entry, and the whole key of
    /// <c>IX_CalculationRun_Month</c> (<c>SR01RunMonthIndex</c>) is known then. No hint: SQL Server 2019 and a build of 2025
    /// refused a named seek (8622), and people would have got an error in place of the document. The runs of the document and those of its whole project are
    /// two questions: the second is asked only when the first has found none.
    /// </remarks>
    public static string NoRunSince(string entry, string project, string document, string period) => $"""
        {NoRunSince("later", $"= {document}", entry, project, period)}
           AND {NoRunSince("laterWhole", "IS NULL", entry, project, period)}
        """;

    private static string NoRunSince(string run, string ofDocument, string entry, string project, string period) => $"""
        (SELECT TOP (1) {run}.Id
           FROM calc.CalculationRun AS {run}
          WHERE {run}.ProjectId = {project} AND {run}.PeriodKey = {period} AND {run}.DocumentId {ofDocument}
            AND {run}.Status IN (N'Current', N'Superseded', N'Succeeded')
            AND {run}.StartedAt > {entry}.ChangedAt) IS NULL
        """;

    /// <summary>Lines "document, moment of the change" for the documents of the month: its map and the list.</summary>
    /// <remarks>
    /// The registries come first: when no formula reads a registry that changed, neither the runs nor the tables of the month are read.
    /// ⛔ The tables of a document are sought by its key, and the registries are joined by hash on the table. Joined on the document, in a
    /// project newer than the statistics the tables of the whole month were gone through again for every document (408 × 401 rows).
    /// </remarks>
    /// <param name="period">Period as it is written in the statement (a parameter).</param>
    public static string BranchOfMonth(string period) => $"""
        SELECT x.DocumentId AS DocumentId, reads.At AS At
          FROM (SELECT tr.TableDefId AS TableDefId, tr.RegistryDefId AS RegistryDefId, rd.DataChangedAt AS At
                  FROM {TableReads} AS tr
                  JOIN cfg.RegistryDef AS rd ON rd.Id = tr.RegistryDefId
                 WHERE rd.DataChangedAt IS NOT NULL) AS reads
          INNER HASH JOIN (SELECT m.DocumentId AS DocumentId, m.RunId AS RunId, m.StartedAt AS StartedAt, m.Since AS Since,
                                  ti.TableDefId AS TableDefId, ti.SheetCopyId AS SheetCopyId
                             FROM {Months(NewestRunsOfMonth(period))} AS m
                            CROSS APPLY (SELECT TOP (2147483647) t.TableDefId AS TableDefId, t.SheetCopyId AS SheetCopyId
                                           FROM doc.TableInstance AS t WITH (FORCESEEK, INDEX(UQ_TableInstance))
                                          WHERE t.PeriodKey = {period} AND t.DocumentId = m.DocumentId) AS ti) AS x
            ON x.TableDefId = reads.TableDefId AND reads.At > x.Since
         WHERE {NotCalculatedSince("reads.At", "reads.RegistryDefId", "x", "x", period)}
        """;

    /// <summary>The same lines for a few named documents: nothing is read until a registry is newer than their month.</summary>
    /// <param name="documents">Source with <c>dd.Id</c> and <c>dd.ProjectId</c>.</param>
    /// <param name="period">As in <see cref="BranchOfMonth"/>.</param>
    public static string BranchOfDocuments(string documents, string period) => $"""
        SELECT x.DocumentId AS DocumentId, rd.DataChangedAt AS At
          FROM {ChangedOf(documents, period)}
        """;

    /// <summary>
    /// The changed registries of one document as one value (JSON of <c>MethodologyStore.FormulaRegistryRow</c>), each with the tables whose
    /// formulas read it and have not been calculated since: it is a column of a statement that runs anyway. Without the table one approved sheet
    /// would hold every sheet that reads any reader of the registry.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    public static string Json(string document, string period) => $"""
        (SELECT DISTINCT rd.Code AS Code, rd.DataChangedAt AS ChangedAt, reads.TableDefId AS TableDefId, reads.SheetCopyId AS SheetCopyId,
                reads.SheetDefId AS SheetDefId, CAST(CASE WHEN verdict.Value = {KeptForApproved} THEN 1 ELSE 0 END AS bit) AS IsKept
           FROM {ReadersInMonth(document, period)}
          CROSS APPLY (SELECT {Verdict("rd.DataChangedAt", "rd.Id", "x", "reads", period, HeldRun)} AS Value) AS verdict
          WHERE verdict.Value > 0
          ORDER BY rd.Code, reads.TableDefId, reads.SheetCopyId
            FOR JSON PATH)
        """;

    /// <summary>
    /// The registries that changed before the last run and after all open sheets were last calculated together, as one value in the shape of
    /// <see cref="Json"/> without the table: a run of ONE sheet stands between. What reads that sheet elsewhere was made from its old number, and the table
    /// that would tell so is the one just calculated. A run of the document ends it, also in a month with an approved sheet
    /// (<see cref="FullCalculation.OpenSheetsSinceOrAssumed"/>). Only while a sheet of the month is open: with every sheet and copy approved no run is
    /// allowed, and nobody could end it. The sheets are those of the tables the document has in the month, as for the job, so a month of an older template
    /// version is judged by its own.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    public static string BeforeSheetRunJson(string document, string period) => $"""
        (SELECT DISTINCT rd.Code AS Code, rd.DataChangedAt AS ChangedAt
           FROM {ReadersInMonth(document, period, $"AND {FullCalculation.LeavesOpenSheetsBehind("r")}")}
          WHERE rd.DataChangedAt <= x.StartedAt
            AND rd.DataChangedAt > {FullCalculation.OpenSheetsSinceOrAssumed("held")}
            AND EXISTS (SELECT 1
                          FROM doc.TableInstance AS oi
                          JOIN cfg.TableDef AS od ON od.Id = oi.TableDefId
                         WHERE oi.PeriodKey = {period} AND oi.DocumentId = x.DocumentId
                           AND NOT EXISTS (SELECT 1
                                             FROM wf.ApprovalState AS oa WITH (FORCESEEK (IX_ApprovalState_Document (DocumentId, PeriodKey)))
                                            WHERE oa.DocumentId = x.DocumentId AND oa.PeriodKey = {period} AND oa.SheetDefId = od.SheetDefId
                                              AND (oa.SheetCopyId = oi.SheetCopyId OR (oa.SheetCopyId IS NULL AND oi.SheetCopyId IS NULL))
                                              AND oa.Status = 2))
            FOR JSON PATH)
        """;

    /// <summary>
    /// The ids (<c>RegistryDefId</c>) of all such registries that the formulas of some tables of the document read. ⚠ <see cref="ChangedReaders"/> fixes the
    /// order of the joins of the whole statement this is written in.
    /// </summary>
    /// <param name="document">As in <see cref="Json"/>.</param>
    /// <param name="period">As in <see cref="Json"/>.</param>
    /// <param name="tables">Parameter with the ids of the tables as JSON.</param>
    public static string OfTables(string document, string period, string tables) => $"""
        SELECT rd.Id AS RegistryDefId
          FROM {ChangedReaders(document, $"(SELECT CAST({period} AS int) AS PeriodKey)")} AS changed
         CROSS APPLY {ReadersInMonth(document, period)}
         WHERE {NotCalculatedSince("rd.DataChangedAt", "rd.Id", "x", "reads", period, HeldRun)}
           AND reads.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON({tables}) AS j)
        """;

    private static string One(string document) => $"(SELECT d0.Id, d0.ProjectId FROM doc.Document AS d0 WHERE d0.Id = {document}) AS dd";

    /// <summary>
    /// The marks of <see cref="Runless"/> for one document as one value, in the shape of <see cref="Json"/> without the table: a column of a statement that
    /// runs anyway. As a statement of its own it was one command more for each month without a run.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    public static string RunlessJson(string document, string period) => $"""
        (SELECT COALESCE(entry.CorrelationId, N'') AS Code, MAX(entry.ChangedAt) AS ChangedAt
           FROM aud.RowChange AS entry
          WHERE entry.DocumentId = {document} AND entry.PeriodKey = {period}
            AND entry.Origin IN ({RunlessOrigins})
            AND {NoRunSince("entry", $"(SELECT pd.ProjectId FROM doc.Document AS pd WHERE pd.Id = {document})", document, period)}
          GROUP BY entry.CorrelationId
            FOR JSON PATH)
        """;

    /// <summary>
    /// The tables of the entries of one origin (<c>FormulasNotWorkedOut</c>, <c>SheetNameChanged</c>) of a month, in a month with a run too, that no run has calculated since: as one JSON object
    /// "table: moment", <c>NULL</c> - none. A seek on the document and the month, only columns of <c>IX_RowChange_Document</c>.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    /// <param name="origin">Origin of the entries; a constant of the code, never a value.</param>
    public static string MarkedTables(string document, string period, string origin) => $"""
        NCHAR(123) + STUFF((SELECT CONCAT(N',"', lost.TableDefId, N'":"', CONVERT(nvarchar(30), MAX(lost.ChangedAt), 126), N'"')
                 FROM aud.RowChange AS lost
                WHERE lost.DocumentId = {document} AND lost.PeriodKey = {period}
                  AND lost.Origin = N'{origin}'
                  AND {NoRunSince("lost", $"(SELECT ld.ProjectId FROM doc.Document AS ld WHERE ld.Id = {document})", document, period)}
                GROUP BY lost.TableDefId
                ORDER BY lost.TableDefId
                  FOR XML PATH(N'')), 1, 1, N'') + NCHAR(125)
        """;

    /// <summary>
    /// The last change of the header of the document that no run of the month has calculated since, <c>NULL</c> - none. It marks every sheet, and a run asked
    /// for one sheet beside a marked one is made a run of the document, so any run that started later ends it. A seek on the document and the month, only
    /// columns of <c>IX_RowChange_Document</c>.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    public static string HeaderChangedAt(string document, string period) => $"""
        (SELECT MAX(header.ChangedAt)
           FROM aud.RowChange AS header
          WHERE header.DocumentId = {document} AND header.PeriodKey = {period}
            AND header.Origin = N'{Application.Documents.CellChangeOrigins.HeaderChanged}'
            AND {NoRunSince("header", $"(SELECT hd.ProjectId FROM doc.Document AS hd WHERE hd.Id = {document})", document, period)})
        """;

    /// <summary>
    /// The registries for a page of documents: each use looks up its own by the key. ⛔ Read as a whole behind a <c>TOP</c>, the server estimates one row for
    /// a project newer than the statistics and reads the whole table again for each use of each document.
    /// </summary>
    private const string RegistryOfUse = "c.Id AS Id, c.Code AS Code, c.DataChangedAt AS DataChangedAt FROM cfg.RegistryDef AS c WITH (FORCESEEK)";

    private static readonly string Held = $"""
        (SELECT MAX(p.Id) AS Id, MAX(p.StartedAt) AS StartedAt, MAX(p.FinishedAt) AS FinishedAt, MAX(p.FullAsOfUtc) AS FullAsOfUtc,
                MAX(p.InputsAsOfUtc) AS InputsAsOfUtc, MAX({FullCalculation.ShortProfile("p")}) AS ModulesProfileJson
           FROM calc.CalculationRun AS p
          WHERE p.Id = x.RunId)
        """;

    /// <summary>The run of <see cref="ReadersOfChanged"/> with its short profile, as a source.</summary>
    private const string HeldRun =
        "(SELECT held.Id AS Id, held.StartedAt AS StartedAt, held.FinishedAt AS FinishedAt, held.ModulesProfileJson AS ModulesProfileJson)";

    /// <summary>The lines of <see cref="ReadersOfChanged"/> whose table has not been calculated since. It ends with a condition: an <c>AND</c> may follow.</summary>
    private static string ChangedOf(string documents, string period) => $"""
        {ReadersOfChanged(documents, period)}
         WHERE {NotCalculatedSince("rd.DataChangedAt", "rd.Id", "x", "reads", period, HeldRun)}
        """;

    /// <summary>
    /// Which tables of the document read which registries that changed after its oldest month was calculated: one row with one JSON value, <c>NULL</c> - none.
    /// It is the first source of a statement that has <see cref="Json"/> or <see cref="BeforeSheetRunJson"/>, under the name <c>changed</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ perf-validation-of-a-year: read here once, not in each month. The uses of a registry are a range of its own index, which holds all that is needed, and
    /// so are the formulas of a table. The join by hash is named: by the estimate the server looked up each use of each formula by its key as soon as the
    /// table of the uses was larger than the document (12 months of 684 uses: 24,400 pages), also when the only registry that changed was of another
    /// template. ⚠ The hint fixes the order of the joins of the whole statement, so it is written in the order it has to run.
    /// ⛔ <c>MAX</c> of one row: without it the server may work the value out again at each use.
    /// </remarks>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="periods">Source with <c>PeriodKey</c> of the months that are asked, with its brackets.</param>
    public static string ChangedReaders(string document, string periods) => $"""
        (SELECT MAX(one.Json) AS Json
           FROM (SELECT (SELECT DISTINCT uses.Id AS r, uses.Code AS c, uses.DataChangedAt AS a, own.TableDefId AS t, own.SheetDefId AS s
                           FROM (SELECT f.Id AS FormulaDefId, td.Id AS TableDefId, td.SheetDefId AS SheetDefId
                                   FROM (SELECT DISTINCT i.TableDefId AS TableDefId
                                           FROM {periods} AS q
                                           JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                             ON i.PeriodKey = q.PeriodKey AND i.DocumentId = {document}) AS ti
                                   JOIN cfg.TableDef AS td ON td.Id = ti.TableDefId
                                   JOIN cfg.FormulaDef AS f WITH (FORCESEEK (IX_FormulaDef_Table (TableDefId))) ON f.TableDefId = td.Id AND f.IsDeleted = 0) AS own
                          INNER HASH JOIN (SELECT ch.Id AS Id, ch.Code AS Code, ch.DataChangedAt AS DataChangedAt, u.SourceId AS SourceId
                                             FROM (SELECT MIN(m.Since) AS Since
                                                     FROM {periods} AS q
                                                    CROSS APPLY {Months(NewestRuns(One(document), "q.PeriodKey"))} AS m) AS oldest
                                             JOIN cfg.RegistryDef AS ch ON ch.DataChangedAt > oldest.Since
                                             JOIN cfg.RegistryUse AS u WITH (FORCESEEK (IX_RegistryUse_Registry (RegistryDefId)))
                                               ON u.RegistryDefId = ch.Id AND u.SourceKind = 0) AS uses
                             ON uses.SourceId = own.FormulaDefId
                            FOR JSON PATH) AS Json) AS one)
        """;

    /// <summary>
    /// One line, <c>1</c> - no formula of the document is behind in any of the months: no registry they read changed after the oldest of them was calculated,
    /// and no month has an entry of <see cref="RunlessOrigins"/> that no run has calculated since. <c>0</c> says only that the months have to be asked.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="periods">As in <see cref="ChangedReaders"/>.</param>
    public static string NothingBehind(string document, string periods) => $"""
        SELECT CASE WHEN changed.Json IS NULL
                     AND NOT EXISTS (SELECT 1
                                       FROM {periods} AS e
                                       JOIN aud.RowChange AS m WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey)))
                                         ON m.DocumentId = {document} AND m.PeriodKey = e.PeriodKey AND m.Origin IN ({RunlessOrigins})
                                      WHERE {NoRunSince("m", $"(SELECT ed.ProjectId FROM doc.Document AS ed WHERE ed.Id = {document})", document, "m.PeriodKey")})
                    THEN 1 ELSE 0 END AS Value
          FROM {ChangedReaders(document, periods)} AS changed
        """;

    /// <summary>
    /// <c>x</c>, <c>held</c>, <c>rd</c> and <c>reads</c> of one month as <see cref="ReadersOfChanged"/>, out of <see cref="ChangedReaders"/>: only the tables
    /// the document has in the month are read here.
    /// </summary>
    /// <param name="document">Document as it is written in the statement.</param>
    /// <param name="period">Period as it is written in the statement: a parameter or a column of an outer source.</param>
    /// <param name="only">One more condition on the newest run <c>r</c>, with its <c>AND</c>: without such a run nothing is looked for.</param>
    private static string ReadersInMonth(string document, string period, string only = "") => $"""
        {Months(NewestRuns(One(document), period), $"WHERE changed.Json IS NOT NULL {only}")} AS x
         CROSS APPLY {Held} AS held
         CROSS APPLY (SELECT DISTINCT TOP (2147483647) ch.RegistryDefId AS RegistryDefId, ch.Code AS Code, ch.DataChangedAt AS DataChangedAt,
                             ch.SheetDefId AS SheetDefId, ch.TableDefId AS TableDefId, ti.SheetCopyId AS SheetCopyId
                        FROM doc.TableInstance AS ti WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                       INNER HASH JOIN OPENJSON(changed.Json)
                             WITH (RegistryDefId int '$.r', Code nvarchar(100) '$.c', DataChangedAt datetime2(3) '$.a', TableDefId int '$.t', SheetDefId int '$.s') AS ch
                          ON ch.TableDefId = ti.TableDefId
                       WHERE ti.PeriodKey = {period} AND ti.DocumentId = x.DocumentId AND ch.DataChangedAt > x.Since) AS reads
         CROSS APPLY (SELECT reads.RegistryDefId AS Id, reads.Code AS Code, reads.DataChangedAt AS DataChangedAt) AS rd
        """;

    /// <summary>
    /// <c>x</c>, <c>rd</c> and <c>reads</c> of named documents. ⛔ A month without a registry that changed is left out first, and the tables come by an
    /// <c>APPLY</c> with <c>TOP</c>, which cuts nothing but is a barrier: usually no registry is newer than the month, and then no formula is read.
    /// The index is named: with a registry that thousands of formulas read the server looked up each of them with its text.
    /// </summary>
    /// <remarks>
    /// ⛔ The <c>APPLY</c> is of the document, not of the registry: with one per registry the formulas of all its tables were read again for each registry
    /// that changed. The months of one document are asked by <see cref="ChangedReaders"/>.
    /// <para>
    /// ⛔ <c>held</c> is the run with a short profile. The profile of a run is up to tens of KB, and what it says was read out of the whole of it again for
    /// each registry and table. ⛔ <c>MAX</c> of one row: without it the server works the short one out again at each use.
    /// </para>
    /// </remarks>
    /// <param name="documents">As in <see cref="BranchOfDocuments"/>.</param>
    /// <param name="period">As in <see cref="BranchOfDocuments"/>.</param>
    private static string ReadersOfChanged(string documents, string period) => $"""
        {Months(NewestRuns(documents, period), $"WHERE EXISTS (SELECT 1 FROM cfg.RegistryDef AS newer WHERE newer.DataChangedAt > {FullCalculation.SinceOrAssumed("r")})")} AS x
         CROSS APPLY {Held} AS held
         CROSS APPLY (SELECT DISTINCT TOP (2147483647) ch.Id AS RegistryDefId, ch.Code AS Code, ch.DataChangedAt AS DataChangedAt,
                             td.SheetDefId AS SheetDefId, ti.TableDefId AS TableDefId, ti.SheetCopyId AS SheetCopyId
                        FROM (SELECT {RegistryOfUse}
                               WHERE c.DataChangedAt > x.Since) AS ch
                        JOIN cfg.RegistryUse AS u ON u.RegistryDefId = ch.Id AND u.SourceKind = 0
                        JOIN cfg.FormulaDef AS f WITH (INDEX(IX_FormulaDef_Table)) ON f.Id = u.SourceId AND f.IsDeleted = 0
                        JOIN doc.TableInstance AS ti
                          ON ti.TableDefId = f.TableDefId AND ti.PeriodKey = {period} AND ti.DocumentId = x.DocumentId
                        JOIN cfg.TableDef AS td ON td.Id = ti.TableDefId) AS reads
         CROSS APPLY (SELECT reads.RegistryDefId AS Id, reads.Code AS Code, reads.DataChangedAt AS DataChangedAt) AS rd
        """;

    /// <summary>
    /// The newest run of each document and since when its month counts as calculated. ⛔ <c>TOP (2147483647)</c> cuts nothing, it is a barrier
    /// for the optimizer: the moment of a run is looked up once per document. Without it the run was looked up once per document and
    /// registry (a month of 202 documents: 9,900 pages of runs instead of 500).
    /// </summary>
    /// <param name="newestRuns">Source with <c>DocumentId</c> and <c>RunId</c>.</param>
    /// <param name="only">Condition on the run <c>r</c>, with its <c>WHERE</c>.</param>
    private static string Months(string newestRuns, string only = "") => $"""
        (SELECT TOP (2147483647) n.DocumentId AS DocumentId, n.RunId AS RunId, r.StartedAt AS StartedAt,
                       {FullCalculation.SinceOrAssumed("r")} AS Since
                  FROM {newestRuns} AS n
                  JOIN calc.CalculationRun AS r WITH (FORCESEEK) ON r.Id = n.RunId {only})
        """;

    /// <summary>
    /// Condition: the change is later than the run, or the run left out the sheet of the table that reads the registry. Otherwise one
    /// approved sheet would keep the whole month out of date for ever, however often the others are calculated.
    /// </summary>
    /// <remarks>
    /// A run leaves out the sheets that are approved when it reads them (it is refused if one is approved later), and all but one if it is
    /// a run of one sheet. The approval at that time comes from the journal; the state alone does not know it once the sheet was
    /// returned and approved again, and an old state may have no journal.
    /// <para>
    /// What an earlier run has calculated is known only from the record of the last one (<see cref="FullCalculation.RecordedOfFormulas"/>): without it every
    /// sheet but the one just calculated would be named after a run of the document followed by a run of one sheet.
    /// </para>
    /// <para>
    /// F406: the first run of a month vouches for it since the earliest approval of a sheet that is behind. The other approved sheets are not named for it:
    /// nobody could end their mark.
    /// </para>
    /// <para>
    /// ⚠ Known limit: a COPY of a sheet that a partial run has calculated after the change and that was approved then is named by the NEXT partial run
    /// (not before it), though its numbers are of after the change: <see cref="Ecr.Application.Calculations.NumbersSince"/> records sheets, not copies. To go on: an entry for each copy in that record of the run's
    /// profile (no migration), and its reading here in place of <c>SheetCopyId IS NULL</c>.
    /// Another one: where the template version changed during the year, the first month has the sheet of the former version, so the first run of a later month
    /// does not find a common number there (<see cref="PartialRunInheritance"/>). To go on: pair the sheets and columns of the versions by their codes.
    /// </para>
    /// <para>
    /// F419: a month returned to work and calculated while a later month is still approved is named as long as its common number is kept for the approved one
    /// (<see cref="KeptYearNumbers"/>): the calculation has left the mark <c>#YEARAPPROVED</c> at the cell. It says so beside the other cases
    /// (<see cref="KeptForApproved"/>), because no calculation can end it before the later month is returned, and it stands in nobody's way.
    /// </para>
    /// <para>
    /// ⛔ The approval is sought by its key. No index holds the moment of the approval, so while the table was small the server read all approvals of the
    /// database again for each table of a document (600 times for 200 documents) rather than look one line up.
    /// </para>
    /// <para>⛔ <c>CASE</c>, not <c>OR</c>: the sheet is looked up only for a change between the moment of the month and the start of its run.</para>
    /// </remarks>
    /// <param name="at">Moment of the change.</param>
    /// <param name="registry">Id of the registry.</param>
    /// <param name="run">Source with <c>StartedAt</c> of the run; <c>x</c> has its id and the document.</param>
    /// <param name="table">Source with <c>TableDefId</c> and <c>SheetCopyId</c> of the table that reads the registry.</param>
    /// <param name="period">Period as it is written in the statement.</param>
    /// <param name="runs">Where the run is read: the table, or <see cref="HeldRun"/> where the statement has it.</param>
    private static string NotCalculatedSince(string at, string registry, string run, string table, string period, string runs = "calc.CalculationRun")
        => $"{Verdict(at, registry, run, table, period, runs)} > 0";

    /// <summary>Value of <see cref="Verdict"/>: calculated, but a number was kept for an approved later month.</summary>
    private const int KeptForApproved = 2;

    /// <summary>The value of <see cref="NotCalculatedSince"/>, with its parameters: 0 - calculated, 1 - not, or <see cref="KeptForApproved"/>.</summary>
    private static string Verdict(string at, string registry, string run, string table, string period, string runs) => $"""
        CASE WHEN {Left(at, run, table, period, runs)} THEN 1
             WHEN EXISTS (SELECT 1
                            FROM calc.FormulaError AS ke WITH (FORCESEEK (IX_FormulaError_Document (DocumentId, PeriodKey)))
                            JOIN cfg.RegistryUse AS ku ON ku.SourceKind = 0 AND ku.SourceId = ke.FormulaDefId AND ku.RegistryDefId = {registry}
                            JOIN cfg.TableDef AS kt ON kt.Id = ke.TableDefId
                           WHERE ke.DocumentId = x.DocumentId AND ke.PeriodKey = {period} AND ke.TableDefId = {table}.TableDefId
                             AND (ke.SheetCopyId = {table}.SheetCopyId OR (ke.SheetCopyId IS NULL AND {table}.SheetCopyId IS NULL))
                             AND ke.ErrorCode = N'{Domain.Entities.Calculations.FormulaError.YearApprovedCode}'
                             AND NOT EXISTS (SELECT 1
                                               FROM wf.ApprovalState AS ks WITH (FORCESEEK, INDEX(UQ_ApprovalState))
                                              WHERE ks.DocumentId = x.DocumentId AND ks.SheetDefId = kt.SheetDefId AND ks.PeriodKey = {period} AND ks.Status = 2
                                                AND (ks.SheetCopyId = ke.SheetCopyId OR (ks.SheetCopyId IS NULL AND ke.SheetCopyId IS NULL)))) THEN {KeptForApproved}
             ELSE 0 END
        """;

    /// <summary>The condition of <see cref="NotCalculatedSince"/> without the kept numbers.</summary>
    private static string Left(string at, string run, string table, string period, string runs) => $"""
        CASE WHEN {at} > {run}.StartedAt THEN 1
             WHEN {table}.SheetCopyId IS NULL
                  AND EXISTS (SELECT 1
                                FROM cfg.TableDef AS kd
                                JOIN {runs} AS kr ON kr.Id = x.RunId
                               WHERE kd.Id = {table}.TableDefId AND {FullCalculation.RecordedOfFormulas("kr", "kd.SheetDefId")} >= {at}) THEN 0
             WHEN EXISTS (SELECT 1
                            FROM cfg.TableDef AS ld
                            JOIN {runs} AS lr ON lr.Id = x.RunId
                            LEFT JOIN wf.ApprovalState AS st WITH (FORCESEEK, INDEX(UQ_ApprovalState))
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
                                       ORDER BY ev.At DESC, ev.Id DESC) = 2)
                             AND CASE WHEN st.Status = 2 AND {FullCalculation.NotLeftBehindByFirst("lr", "st", at)} THEN 0
                                      WHEN {FullCalculation.OnlyForKept("lr", at)} THEN 0
                                      ELSE 1 END = 1) THEN 1
             ELSE 0 END = 1
        """;

    /// <summary>
    /// fx-registry-change-month-without-run: the lines "document, month, table, registry, moment of the change" of the months WITHOUT any
    /// current run (its own or of the whole project) whose template formulas read a registry that changed after the month was calculated by
    /// edits. It decides what the job of <c>RegistryMonthMarks</c> stores; the readers look for the stored answer.
    /// </summary>
    /// <param name="registry">The registry as it is written in the statement.</param>
    /// <param name="period">The month as it is written in the statement.</param>
    /// <param name="documents">JSON array of the ids of the documents as it is written in the statement.</param>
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
    /// The order of the joins is fixed by the hash join. First the columns that read THIS registry, as a small set: the formulas of all
    /// registries that ever changed were read here for each month. Then the documents without a run and their tables of the month, one
    /// seek for each document. The stored value is an <c>EXISTS</c> that stops at the first row (a seek on the key <c>PeriodKey, TableRowId</c> of
    /// <c>doc.CellValue</c>). It ends with the last condition: a <c>WHERE</c> is not to follow.
    /// </para>
    /// </remarks>
    public static string EditOnly(string registry, string period, string documents) => $"""
        SELECT x.DocumentId AS DocumentId, {period} AS PeriodKey, x.TableDefId AS TableDefId, x.TableInstanceId AS TableInstanceId,
               rd.Id AS RegistryDefId, rd.Code AS Code, rd.DataChangedAt AS ChangedAt
          FROM (SELECT DISTINCT f.TableDefId AS TableDefId, f.ColumnDefId AS ColumnDefId
                  FROM cfg.RegistryUse AS u
                  JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
                 WHERE u.RegistryDefId = {registry} AND u.SourceKind = 0) AS reads
          INNER HASH JOIN (SELECT d.Id AS DocumentId, ti.Id AS TableInstanceId, ti.TableDefId AS TableDefId,
                                  ti.SheetCopyId AS SheetCopyId, ti.CreatedAt AS CreatedAt
                             FROM (SELECT TOP (2147483647) dd.Id AS Id
                                     FROM (SELECT DISTINCT CAST(j.[value] AS bigint) AS Id FROM OPENJSON({documents}) AS j) AS ids
                                     JOIN doc.Document AS dd ON dd.Id = ids.Id
                                    WHERE NOT EXISTS (SELECT 1
                                                        FROM calc.CalculationRun AS r
                                                       WHERE r.ProjectId = dd.ProjectId
                                                         AND r.PeriodKey = {period}
                                                         AND r.Status = N'Current'
                                                         AND (r.DocumentId IS NULL OR r.DocumentId = dd.Id))) AS d
                            CROSS APPLY (SELECT TOP (2147483647) t.Id, t.TableDefId, t.SheetCopyId, t.CreatedAt
                                           FROM doc.TableInstance AS t WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                          WHERE t.PeriodKey = {period} AND t.DocumentId = d.Id) AS ti) AS x
            ON x.TableDefId = reads.TableDefId
          JOIN cfg.RegistryDef AS rd ON rd.Id = {registry}
         WHERE x.CreatedAt < rd.DataChangedAt
           AND EXISTS (SELECT 1
                         FROM doc.TableRow AS tr
                        WHERE tr.PeriodKey = {period}
                          AND tr.TableInstanceId = x.TableInstanceId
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
                               ON st.DocumentId = x.DocumentId AND st.SheetDefId = ld.SheetDefId AND st.PeriodKey = {period}
                              AND (st.SheetCopyId = x.SheetCopyId OR (st.SheetCopyId IS NULL AND x.SheetCopyId IS NULL))
                            WHERE ld.Id = x.TableDefId
                              AND st.Status = 2
                              AND st.ApprovedAt >= rd.DataChangedAt)
        """;

    /// <summary>The newest current run of each document of the month; a document without a run costs nothing.</summary>
    private static string NewestRunsOfMonth(string period) => $"""
        (SELECT mr.DocumentId AS DocumentId, MAX(mr.RunId) AS RunId
                  FROM {RunsOfMonth(period)} AS mr
                 GROUP BY mr.DocumentId)
        """;

    /// <summary>
    /// Pairs "document, current run of the month that may have its numbers": its own run and the run of its whole project.
    /// </summary>
    /// <remarks>
    /// ⛔ It starts from the projects and takes the runs of the month of each. From the documents, every document of the database was looked
    /// up twice, also those without a run in the month (12,500 documents: 77,000 pages). The document of a run is sought too: left to itself the
    /// server kept all documents in a spool and went through them for every run. The inner <c>TOP</c> cuts nothing: it keeps the
    /// projects in the plan. With very many small projects the server may read the index of current runs once instead.
    /// </remarks>
    /// <param name="period">Period as it is written in the statement.</param>
    public static string RunsOfMonth(string period) => $"""
        (SELECT dr.Id AS DocumentId, r1.Id AS RunId
                  FROM (SELECT TOP (2147483647) cur.Id AS Id, cur.ProjectId AS ProjectId, cur.DocumentId AS DocumentId
                          FROM (SELECT TOP (2147483647) p0.Id AS Id FROM doc.Project AS p0) AS p
                          JOIN calc.CalculationRun AS cur WITH (INDEX(UX_CalculationRun_Current))
                            ON cur.ProjectId = p.Id AND cur.PeriodKey = {period} AND cur.Status = N'Current') AS r1
                 CROSS APPLY (SELECT d1.Id AS Id
                                FROM doc.Document AS d1 WITH (FORCESEEK(PK_Document (Id)))
                               WHERE d1.Id = r1.DocumentId AND d1.ProjectId = r1.ProjectId
                              UNION ALL
                              SELECT d2.Id AS Id
                                FROM doc.Document AS d2 WITH (FORCESEEK(UQ_Document (ProjectId)))
                               WHERE r1.DocumentId IS NULL AND d2.ProjectId = r1.ProjectId) AS dr)
        """;

    /// <summary>The newest current run of each of a few named documents, its own or of the whole project.</summary>
    /// <remarks>
    /// Every document looks its runs up by the whole key (project, month, document): two seeks per document, so it is only for documents
    /// that the caller named. For a month see <see cref="RunsOfMonth"/>.
    /// The index is filtered to current runs. The document is read once.
    /// </remarks>
    private static string NewestRuns(string documents, string period) => $"""
        (SELECT dd.Id AS DocumentId, MAX(r1.Id) AS RunId
                  FROM {documents}
                 CROSS APPLY (SELECT own.Id AS Id
                                FROM calc.CalculationRun AS own {RunSeek}
                               WHERE own.ProjectId = dd.ProjectId AND own.PeriodKey = {period} AND own.DocumentId = dd.Id
                                 AND own.Status = N'Current'
                              UNION ALL
                              SELECT whole.Id AS Id
                                FROM calc.CalculationRun AS whole {RunSeek}
                               WHERE whole.ProjectId = dd.ProjectId AND whole.PeriodKey = {period} AND whole.DocumentId IS NULL
                                 AND whole.Status = N'Current') AS r1
                 GROUP BY dd.Id)
        """;

    private const string RunSeek = "WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))";

    private const string TableReads = """
        (SELECT DISTINCT f.TableDefId AS TableDefId, u.RegistryDefId AS RegistryDefId
                          FROM cfg.RegistryUse AS u
                          JOIN cfg.FormulaDef AS f ON f.Id = u.SourceId AND f.IsDeleted = 0
                         WHERE u.SourceKind = 0)
        """;
}
