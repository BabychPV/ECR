using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IBindingMonthStore"/>: one statement per question.</summary>
/// <param name="db">Context.</param>
/// <param name="clock">Clock of the marks; <c>null</c> - the system one.</param>
public sealed class BindingMonthStore(EcrDbContext db, IClock? clock = null) : IBindingMonthStore
{
    /// <inheritdoc />
    /// <remarks>
    /// No index of the instances starts with the table. The documents concerned are looked up one by one while they are few; otherwise the
    /// whole index is read once, which is then cheaper. Concerned are the documents of the template in the projects that have, or had in some
    /// month, a version with one of the tables: a document on another version of the template has instances of other tables only.
    /// A copy of a sheet has an approval of its own, so it is a line of its own: one open copy keeps the month open.
    /// </remarks>
    public async Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => tableDefIds.Count == 0
            ? []
            : await ListCalculatedAsync(tableDefIds, await FewDocumentsAsync(db, tableDefIds, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>The same answer both ways.</summary>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="byDocument">Look up the documents concerned instead of reading the index of all instances.</param>
    /// <param name="ct">Cancellation.</param>
    internal async Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(
        IReadOnlyCollection<int> tableDefIds, bool byDocument, CancellationToken ct)
    {
        // Few documents: every join looks up what it needs, whatever the statistics of the other documents say.
        var (instances, join) = byDocument ? (InstancesOfConcerned, "INNER LOOP JOIN") : ("doc.TableInstance", "JOIN");

        // Neither may be left to the server there: with old statistics it read every run and every month of the database.
        var (period, run) = byDocument
            ? ("doc.Period AS pe WITH (FORCESEEK (UQ_Period (ProjectId, PeriodKey)))", CurrentRunSought)
            : ("doc.Period AS pe", CurrentRun);

        // ⛔ The hash join reads the instances once; joined table by table it was the whole index for each of them.
        return await db.Database
            .SqlQuery<CalculatedTableMonth>(FormattableStringFactory.Create($$"""
                SELECT d.Id AS DocumentId, pe.PeriodKey AS PeriodKey, pe.PeriodEnd AS PeriodEnd, d.ProjectId AS ProjectId,
                       CAST(MIN(CASE WHEN a.Status = 2 THEN 1 ELSE 0 END) AS bit) AS Approved
                  FROM (SELECT DISTINCT ti.DocumentId AS DocumentId, ti.PeriodKey / 100 AS Yr, td.SheetDefId AS SheetDefId,
                               ti.SheetCopyId AS SheetCopyId, tv.WorkflowMode AS WorkflowMode
                          FROM {{AskedTables}}
                         INNER HASH JOIN {{instances}} AS ti ON ti.TableDefId = td.Id) AS y
                  {{join}} doc.Document AS d ON d.Id = y.DocumentId
                  {{join}} {{period}}
                    ON pe.ProjectId = d.ProjectId
                   AND pe.PeriodKey BETWEEN y.Yr * 100 + 1 AND y.Yr * 100 + 99
                  LEFT {{(byDocument ? "LOOP " : string.Empty)}}JOIN wf.ApprovalState AS a
                    ON a.DocumentId = d.Id AND a.SheetDefId = y.SheetDefId AND a.PeriodKey = pe.PeriodKey
                   AND ISNULL(a.SheetCopyId, 0) = ISNULL(y.SheetCopyId, 0) AND y.WorkflowMode = 0
                 WHERE EXISTS ({{run}})
                   AND {{NoSnapshot("pe.PeriodKey")}}
                 GROUP BY d.Id, d.ProjectId, pe.PeriodKey, pe.PeriodEnd
                """, JsonSerializer.Serialize(tableDefIds)))
            .OrderBy(m => m.DocumentId).ThenBy(m => m.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Whether looking up the documents concerned is cheaper than reading the index of all instances. A document costs some pages in each of
    /// its twelve months, a page of the index holds about 180 instances; the number of instances comes from the metadata. The count stops at the
    /// first document that is too many.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="pagesPerMonth">What a document costs in a month: about four pages for its tables alone, more where the statement asks further.</param>
    internal static async Task<bool> FewDocumentsAsync(
        EcrDbContext db, IReadOnlyCollection<int> tableDefIds, CancellationToken ct, int pagesPerMonth = 4)
        => await db.Database
            .SqlQuery<int>(FormattableStringFactory.Create($$"""
                SELECT CASE WHEN (SELECT COUNT_BIG(*)
                                    FROM (SELECT TOP (few.Documents + 1) own.Id FROM {{ConcernedDocuments}}) AS counted) <= few.Documents
                            THEN 1 ELSE 0 END AS Value
                  FROM (SELECT ISNULL(SUM(p.rows), 0) / (12 * {1} * 180) AS Documents
                          FROM sys.partitions AS p
                         WHERE p.object_id = OBJECT_ID(N'doc.TableInstance') AND p.index_id IN (0, 1)) AS few
                """, JsonSerializer.Serialize(tableDefIds), pagesPerMonth))
            .SingleAsync(ct)
            .ConfigureAwait(false) == 1;

    /// <summary>A current run of the document or of its project in the month.</summary>
    private const string CurrentRun = """
        SELECT 1 FROM calc.CalculationRun AS r
         WHERE r.ProjectId = d.ProjectId AND r.PeriodKey = pe.PeriodKey AND r.Status = N'Current'
           AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
        """;

    /// <summary>The same by two seeks of the whole key: by the month alone every document would read the runs of all documents of its project.</summary>
    private const string CurrentRunSought = """
        SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
         WHERE r.ProjectId = d.ProjectId AND r.PeriodKey = pe.PeriodKey AND r.Status = N'Current' AND r.DocumentId = d.Id
         UNION ALL
        SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
         WHERE r.ProjectId = d.ProjectId AND r.PeriodKey = pe.PeriodKey AND r.Status = N'Current' AND r.DocumentId IS NULL
        """;

    private const string AskedTables = """
        (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON({0}) AS j) AS t
        JOIN cfg.TableDef AS td ON td.Id = t.Id
        JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
        JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
        """;

    /// <summary>
    /// The projects with a version of the asked tables, now or in earlier months, with its template. The version of a project without a line of
    /// its template stands in the project itself.
    /// </summary>
    internal const string AskedProjects = $"""
        (SELECT DISTINCT has.ProjectId AS ProjectId, v.TemplateId AS TemplateId
           FROM (SELECT DISTINCT tv.Id AS Id, tv.TemplateId AS TemplateId FROM {AskedTables}) AS v
          CROSS APPLY (SELECT p.Id AS ProjectId FROM doc.Project AS p WHERE p.TemplateVersionId = v.Id
                        UNION ALL
                       SELECT pt.ProjectId FROM doc.ProjectTemplate AS pt
                        WHERE pt.CurrentTemplateVersionId = v.Id AND pt.TemplateId = v.TemplateId
                        UNION ALL
                       SELECT line.ProjectId FROM doc.ProjectTemplateVersion AS line
                        WHERE line.TemplateVersionId = v.Id AND line.TemplateId = v.TemplateId) AS has)
        """;

    /// <summary>
    /// Documents of the asked templates in these projects. A document that names no template is of the main template of its project (the start of
    /// the application writes it in), so it is looked up too.
    /// </summary>
    /// <remarks>The join hint fixes the order of the whole statement; what is composed further has its own text (<see cref="InstancesOfTables"/>).</remarks>
    private const string ConcernedDocuments = $"""
        {AskedProjects} AS asked
          INNER LOOP JOIN doc.Document AS own WITH (FORCESEEK (UQ_Document (ProjectId)))
             ON own.ProjectId = asked.ProjectId AND (own.TemplateId = asked.TemplateId OR own.TemplateId IS NULL)
        """;

    /// <summary>All instances of the documents concerned, in the order in which they are looked up.</summary>
    private const string InstancesOfConcerned = $"""
        (SELECT i.DocumentId, i.PeriodKey, i.TableDefId, i.SheetCopyId
           FROM {ConcernedDocuments}
          INNER LOOP JOIN doc.Period AS op ON op.ProjectId = own.ProjectId
          INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
             ON i.PeriodKey = op.PeriodKey AND i.DocumentId = own.Id)
        """;

    /// <summary>
    /// The instances of the asked tables (<c>{0}</c>, ids as JSON), looked up by the documents concerned: for a query composed over it. A document
    /// without a template of its own may come twice, when its project has two of the asked templates: the caller is distinct.
    /// </summary>
    /// <remarks>
    /// ⛔ Each TOP is above every possible number of rows and leaves nothing out: it keeps the look-up apart from the rest of the statement. As
    /// plain joins the server refused the statement (8622) as soon as the asked tables were a condition here; a join hint would fix the order of the
    /// composed part too.
    /// </remarks>
    internal const string InstancesOfTables = $$"""
        SELECT i.*
          FROM {{AskedProjects}} AS asked
         CROSS APPLY (SELECT TOP (2147483647) own.Id
                        FROM doc.Document AS own WITH (FORCESEEK (UQ_Document (ProjectId)))
                       WHERE own.ProjectId = asked.ProjectId AND (own.TemplateId = asked.TemplateId OR own.TemplateId IS NULL)) AS o
          JOIN doc.Period AS op ON op.ProjectId = asked.ProjectId
         CROSS APPLY (SELECT TOP (2147483647) ti.*
                        FROM doc.TableInstance AS ti WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                       WHERE ti.PeriodKey = op.PeriodKey AND ti.DocumentId = o.Id
                         AND ti.TableDefId IN (SELECT CAST(a.[value] AS int) FROM OPENJSON({0}) AS a)) AS i
        """;

    /// <inheritdoc />
    public Task<int> MarkAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
        => MarkAsync(tableDefIds, months, CellChangeOrigins.CalculationSettings, ct);

    /// <inheritdoc />
    public Task<int> MarkPublishedAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
        => MarkAsync(tableDefIds, months, CellChangeOrigins.MethodologyPublished, ct);

    private async Task<int> MarkAsync(
        IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, string origin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        ArgumentNullException.ThrowIfNull(months);
        var open = months.Where(m => !m.Approved).ToList();
        if (open.Count == 0)
        {
            return 0;
        }

        var written = 0;
        var sheets = await db.TableDefs.AsNoTracking().Where(t => tableDefIds.Contains(t.Id)).Select(t => t.SheetDefId).Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var project in open.GroupBy(m => m.ProjectId).OrderBy(g => g.Key))
        {
            written += await OutOfDateMarks
                .MarkAsync(
                    db, clock ?? new SystemClock(), project.Key,
                    [.. project.SelectMany(m => sheets.Select(s => new OutOfDateMarks.SheetMonth(m.DocumentId, m.PeriodKey, s)))],
                    origin, ct)
                .ConfigureAwait(false);
        }

        return written;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Three ways a number can change, all by results that the current run already holds:
    /// (a) results of the bound output; (b) the month columns of calculated rows are shown by the code of the column for any methodology
    /// bound to the table, so the last binding of a methodology carries them all; (c) results without a table instance (runs before
    /// instances were recorded): the next run calculates an approved sheet that has no results of its own, so a switched on binding would
    /// bring a new number into it.
    /// Results without an instance count for every table: it is not known whose they are.
    /// The number of a column of the whole year lives in the first month and is shown in every month: there (a) asks that month. Only in a project of
    /// months: every period of the others has a copy with its own number.
    /// </remarks>
    public async Task<IReadOnlyList<ApprovedSheetNumbers>> ListApprovedWithNumbersAsync(
        BindingNumbersQuestion change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);

        return await db.Database
            .SqlQuery<ApprovedSheetNumbers>(FormattableStringFactory.Create($$"""
                SELECT a.DocumentId AS DocumentId, a.PeriodKey AS PeriodKey, a.SheetDefId AS SheetDefId, a.SheetCopyId AS SheetCopyId,
                       (SELECT kp.PeriodKind FROM doc.Document AS kd JOIN doc.Project AS kp ON kp.Id = kd.ProjectId
                         WHERE kd.Id = a.DocumentId) AS PeriodKind
                  FROM {{SheetOfTable}}
                  JOIN wf.ApprovalState AS a ON a.SheetDefId = sd.Id AND a.Status = 2 AND a.ApprovedBindingSetId IS NULL
                 WHERE td.Id = {0}
                   AND {{NoSnapshot("a.PeriodKey")}}
                   AND (EXISTS (SELECT 1
                                 FROM (SELECT yd.Id AS DocumentId, MIN(pe.PeriodKey) AS PeriodKey
                                         FROM doc.Document AS yd
                                         JOIN doc.Period AS pe ON pe.ProjectId = yd.ProjectId
                                          AND pe.PeriodKey BETWEEN a.PeriodKey / 100 * 100 + 1 AND a.PeriodKey / 100 * 100 + 99
                                        WHERE yd.Id = a.DocumentId
                                        GROUP BY yd.Id) AS ym
                                CROSS JOIN {{ResultsOfFirstMonth}}
                                WHERE tv.Layout = 1 AND a.SheetCopyId IS NULL AND td.LayoutKind IN (0, 3) AND {{OfMonths}}
                                  AND EXISTS (SELECT 1 FROM cfg.ColumnDef AS yc WHERE yc.Id = {1} AND yc.IsMonthColumn = 0)
                                  AND {{OfTable("{0}")}} AND v.MethodologyId = {2} AND cr.OutputCode = {3})
                     OR EXISTS (SELECT 1
                                 FROM {{CurrentResults}}
                                WHERE {{OfTable("{0}")}}
                                  AND ((v.MethodologyId = {2}
                                        AND (cr.OutputCode = {3}
                                             OR (EXISTS (SELECT 1 FROM cfg.ColumnDef AS mc
                                                          WHERE mc.TableDefId = {0} AND mc.IsMonthColumn = 1 AND mc.Code = cr.OutputCode)
                                                 AND NOT EXISTS (SELECT 1 FROM cfg.CalculationBinding AS o
                                                                  WHERE o.TableDefId = {0} AND o.MethodologyId = {2} AND o.IsActive = 1
                                                                    AND NOT (o.ColumnDefId = {1} AND o.OutputCode = {3})))))
                                       OR ({4} = CAST(1 AS bit)
                                           AND cr.TableInstanceId IS NULL
                                           AND NOT EXISTS (SELECT 1
                                                             FROM calc.CalculationResult AS own
                                                             JOIN doc.TableInstance AS oi
                                                               ON oi.Id = own.TableInstanceId AND oi.PeriodKey = own.PeriodKey
                                                              AND oi.TableDefId = {0}
                                                            WHERE own.CalculationRunId = r.Id
                                                              AND own.PeriodKey = a.PeriodKey
                                                              AND own.DocumentId = a.DocumentId)))))
                """, change.TableDefId, change.ColumnDefId, change.MethodologyId, change.OutputCode, change.SwitchesOn))
            .OrderBy(s => s.DocumentId).ThenBy(s => s.PeriodKey).ThenBy(s => s.SheetCopyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Which results a month shows: a column of the whole year has those of the first month, a month column only those of its own month. A month
    /// column whose code is that of the output shows it without the binding. Switched on or off: all rows, if the methodology fills another column;
    /// another condition: the rows that meet only one of the two. A column of the year keeps its number while a month of it is approved.
    /// </remarks>
    public async Task<IReadOnlyList<SubmittedSheetNumbers>> NoteSubmittedAsync(BindingNumbersQuestion change, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);

        var ofRow = change.Conditions is null ? string.Empty : $"AND ({MeetsBefore}) <> ({MeetsAfter})";
        var ofTable = change.Conditions is null
            ? "AND EXISTS (SELECT 1 FROM cfg.CalculationBinding AS o WHERE o.TableDefId = {0} AND o.MethodologyId = {2} AND o.IsActive = 1 "
              + "AND NOT (o.ColumnDefId = {1} AND o.OutputCode = {3}))"
            : string.Empty;
        var sheets = await db.Database
            .SqlQuery<SubmittedSheetNumbers>(FormattableStringFactory.Create($$"""
                SELECT a.DocumentId, a.PeriodKey, a.SheetDefId, a.SheetCopyId, sd.Code AS SheetCode, sd.TemplateVersionId, n.Numbers
                  FROM {{SheetOfTable}}
                  JOIN cfg.ColumnDef AS col ON col.Id = {1} AND col.TableDefId = td.Id
                  JOIN wf.ApprovalState AS a ON a.SheetDefId = sd.Id AND a.Status = 1
                 CROSS APPLY (SELECT CAST(CASE WHEN tv.Layout = 1 AND a.SheetCopyId IS NULL AND td.LayoutKind IN (0, 3) AND {{OfMonths}} THEN 1 ELSE 0 END AS bit)
                                     AS IsOne) AS yr
                 CROSS APPLY (SELECT a.DocumentId AS DocumentId,
                                     CASE WHEN yr.IsOne = 1 AND col.IsMonthColumn = 0
                                          THEN (SELECT MIN(pe.PeriodKey)
                                                  FROM doc.Document AS yd
                                                  JOIN doc.Period AS pe ON pe.ProjectId = yd.ProjectId
                                                   AND pe.PeriodKey BETWEEN a.PeriodKey / 100 * 100 + 1 AND a.PeriodKey / 100 * 100 + 99
                                                 WHERE yd.Id = a.DocumentId)
                                          ELSE a.PeriodKey END AS PeriodKey) AS src
                 CROSS APPLY (SELECT COUNT(*) AS Numbers
                                FROM {{CurrentResultsOf("src")}}
                                JOIN doc.TableInstance AS ti
                                  ON ti.Id = cr.TableInstanceId AND ti.PeriodKey = cr.PeriodKey AND ti.TableDefId = {0}
                                 AND ISNULL(ti.SheetCopyId, 0) = ISNULL(a.SheetCopyId, 0)
                               WHERE v.MethodologyId = {2} AND cr.OutputCode = {3} {{ofRow}}) AS n
                 WHERE td.Id = {0} AND n.Numbers > 0
                   AND {{NoSnapshot("a.PeriodKey")}}
                   {{ofTable}}
                   AND NOT (col.IsMonthColumn = 1 AND (col.Code = {3} OR (yr.IsOne = 1 AND col.MonthNumber <> a.PeriodKey % 100)))
                   AND NOT (yr.IsOne = 1 AND col.IsMonthColumn = 0
                            AND EXISTS (SELECT 1 FROM wf.ApprovalState AS held
                                         WHERE held.DocumentId = a.DocumentId AND held.SheetDefId = a.SheetDefId AND held.SheetCopyId IS NULL
                                           AND held.Status = 2
                                           AND held.PeriodKey BETWEEN a.PeriodKey / 100 * 100 + 1 AND a.PeriodKey / 100 * 100 + 99))
                """, change.TableDefId, change.ColumnDefId, change.MethodologyId, change.OutputCode,
                BindingCondition.Pairs(change.Conditions?.Before) ?? "[]", BindingCondition.Pairs(change.Conditions?.After) ?? "[]"))
            .OrderBy(s => s.DocumentId).ThenBy(s => s.PeriodKey).ThenBy(s => s.SheetCopyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        await SubmittedSheetResultNote
            .WriteAsync(db, now, [.. sheets.Select(s => (s.DocumentId, s.PeriodKey, s.SheetDefId, s.SheetCopyId ?? 0L, s.Numbers))], ct)
            .ConfigureAwait(false);
        return sheets;
    }

    /// <inheritdoc />
    /// <remarks>The start of a run is stored in whole milliseconds, cut down: a run of the same millisecond may look older than the
    /// change. A run of a whole year names no month: it counts when its project has one of the tables in any month.
    /// The runs going on are a handful with an index of their own. The finished ones are sought in the projects of the tables by their end, which is
    /// not before their start; a current run without an end is not left out either.</remarks>
    public async Task<bool> RunOverlapsAsync(IReadOnlyCollection<int> tableDefIds, DateTime since, bool alsoRunning, CancellationToken ct)
    {
        var start = since.AddMilliseconds(-1);
        return await db.Database
            .SqlQuery<int>(FormattableStringFactory.Create($$"""
                SELECT CASE WHEN EXISTS (
                         SELECT 1
                           FROM (SELECT going.ProjectId, going.PeriodKey, going.DocumentId
                                   FROM calc.CalculationRun AS going WITH (FORCESEEK (IX_CalculationRun_Running (StartedAt)))
                                  WHERE going.Status = N'Running' AND going.StartedAt >= {1}
                                  UNION ALL
                                 SELECT ended.ProjectId, ended.PeriodKey, ended.DocumentId
                                   FROM (SELECT DISTINCT concerned.ProjectId AS ProjectId FROM {{AskedProjects}} AS concerned) AS project
                                  CROSS APPLY (SELECT f.ProjectId, f.PeriodKey, f.DocumentId, f.StartedAt
                                                 FROM calc.CalculationRun AS f WITH (FORCESEEK (IX_CalculationRun_Project_FinishedAt (ProjectId, FinishedAt)))
                                                WHERE f.ProjectId = project.ProjectId AND f.FinishedAt >= {2} AND f.Status = N'Current'
                                                UNION ALL
                                               SELECT o.ProjectId, o.PeriodKey, o.DocumentId, o.StartedAt
                                                 FROM calc.CalculationRun AS o WITH (FORCESEEK (IX_CalculationRun_Project_FinishedAt (ProjectId, FinishedAt)))
                                                WHERE o.ProjectId = project.ProjectId AND o.FinishedAt IS NULL AND o.Status = N'Current') AS ended
                                  WHERE ended.StartedAt >= {2}) AS r
                          WHERE EXISTS (SELECT 1
                                          FROM doc.Document AS d
                                          JOIN doc.TableInstance AS ti
                                            ON ti.DocumentId = d.Id
                                           AND ti.PeriodKey BETWEEN COALESCE(r.PeriodKey / 100 * 100 + 1, 0) AND COALESCE(r.PeriodKey / 100 * 100 + 99, 999999)
                                           AND ti.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({0}) AS j)
                                         WHERE d.ProjectId = r.ProjectId AND (r.DocumentId IS NULL OR r.DocumentId = d.Id)))
                       THEN 1 ELSE 0 END AS Value
                """, JsonSerializer.Serialize(tableDefIds), alsoRunning ? new DateTime(1900, 1, 1) : start, start))
            .SingleAsync(ct)
            .ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The question starts at the runs, not at the documents: those going on are a handful with an index of their own, and the finished ones are sought by
    /// their end in the projects of the tables. An end is stored in whole milliseconds, cut down. A run without a month is no calculation of one.
    /// </remarks>
    public async Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedDuringAsync(
        IReadOnlyCollection<int> tableDefIds, DateTime since, DateTime until, CancellationToken ct)
        => tableDefIds.Count == 0
            ? []
            : await db.Database
                .SqlQuery<CalculatedTableMonth>(FormattableStringFactory.Create($$"""
                    SELECT d.Id AS DocumentId, pe.PeriodKey AS PeriodKey, pe.PeriodEnd AS PeriodEnd, d.ProjectId AS ProjectId,
                           CAST(MIN(CASE WHEN a.Status = 2 THEN 1 ELSE 0 END) AS bit) AS Approved
                      FROM (SELECT going.ProjectId, going.PeriodKey, going.DocumentId
                              FROM calc.CalculationRun AS going WITH (FORCESEEK (IX_CalculationRun_Running (StartedAt)))
                             WHERE going.Status = N'Running' AND going.StartedAt <= {2} AND going.PeriodKey IS NOT NULL
                             UNION
                            SELECT ended.ProjectId, ended.PeriodKey, ended.DocumentId
                              FROM (SELECT DISTINCT concerned.ProjectId AS ProjectId FROM {{AskedProjects}} AS concerned) AS project
                             INNER LOOP JOIN calc.CalculationRun AS ended WITH (FORCESEEK (IX_CalculationRun_Project_FinishedAt (ProjectId, FinishedAt)))
                                ON ended.ProjectId = project.ProjectId AND ended.FinishedAt >= {1}
                             WHERE ended.Status = N'Current' AND ended.StartedAt <= {2} AND ended.PeriodKey IS NOT NULL) AS run
                     INNER LOOP JOIN doc.Document AS d ON d.ProjectId = run.ProjectId AND (run.DocumentId IS NULL OR run.DocumentId = d.Id)
                     INNER LOOP JOIN doc.Period AS pe ON pe.ProjectId = run.ProjectId AND pe.PeriodKey = run.PeriodKey
                     INNER LOOP JOIN doc.Period AS ofYear ON ofYear.ProjectId = run.ProjectId
                       AND ofYear.PeriodKey BETWEEN run.PeriodKey / 100 * 100 + 1 AND run.PeriodKey / 100 * 100 + 99
                     INNER LOOP JOIN doc.TableInstance AS ti WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                        ON ti.PeriodKey = ofYear.PeriodKey AND ti.DocumentId = d.Id
                     INNER LOOP JOIN cfg.TableDef AS td ON td.Id = ti.TableDefId
                       AND td.Id IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({0}) AS j)
                     INNER LOOP JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                     INNER LOOP JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                      LEFT LOOP JOIN wf.ApprovalState AS a
                        ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = pe.PeriodKey
                       AND ISNULL(a.SheetCopyId, 0) = ISNULL(ti.SheetCopyId, 0) AND tv.WorkflowMode = 0
                     WHERE {{NoSnapshot("pe.PeriodKey")}}
                     GROUP BY d.Id, d.ProjectId, pe.PeriodKey, pe.PeriodEnd
                    """, JsonSerializer.Serialize(tableDefIds), since.AddMilliseconds(-1), until))
                .OrderBy(m => m.DocumentId).ThenBy(m => m.PeriodKey)
                .ToListAsync(ct)
                .ConfigureAwait(false);

    /// <summary>The month has no values saved when the year was archived: such a month shows the saved bindings.</summary>
    private static string NoSnapshot(string period)
        => $"NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS snap WHERE snap.PeriodKey = {period})";

    /// <summary>The table with its sheet, when the version has approval at all: without it an old state locks nothing.</summary>
    private const string SheetOfTable =
        "(cfg.TableDef AS td JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId "
        + "JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.WorkflowMode = 0)";

    /// <summary>The document is kept once for the year only in a project of months; a project of quarters or of its own periods has a copy for every period.</summary>
    private const string OfMonths =
        "EXISTS (SELECT 1 FROM doc.Document AS md JOIN doc.Project AS mp ON mp.Id = md.ProjectId AND mp.PeriodKind = 0 WHERE md.Id = a.DocumentId)";

    private static readonly string CurrentResults = CurrentResultsOf("a");

    private static readonly string ResultsOfFirstMonth = CurrentResultsOf("ym");

    private static readonly string MeetsBefore = Meets("{4}");

    private static readonly string MeetsAfter = Meets("{5}");

    private static string Meets(string pairs)
        => $"CASE WHEN {BindingCondition.Holds(pairs, "{0}", "a.DocumentId", "src.PeriodKey", "ISNULL(a.SheetCopyId, 0)", "cr.SourceRowKey")} THEN 1 ELSE 0 END";

    /// <summary>Results of the current runs of the month of <paramref name="month"/> (<c>DocumentId</c>, <c>PeriodKey</c>).</summary>
    private static string CurrentResultsOf(string month) => $"""
        doc.Document AS d
        JOIN calc.CalculationRun AS r
          ON r.ProjectId = d.ProjectId AND r.PeriodKey = {month}.PeriodKey AND r.Status = N'Current'
         AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
        JOIN calc.CalculationResult AS cr
          ON cr.CalculationRunId = r.Id AND cr.PeriodKey = {month}.PeriodKey AND cr.DocumentId = {month}.DocumentId
        JOIN calc.MethodologyVersion AS v ON v.Id = cr.MethodologyVersionId AND d.Id = {month}.DocumentId
        """;

    private static string OfTable(string tableDefId) => $"""
        (cr.TableInstanceId IS NULL
         OR EXISTS (SELECT 1 FROM doc.TableInstance AS ti
                     WHERE ti.Id = cr.TableInstanceId AND ti.PeriodKey = cr.PeriodKey AND ti.TableDefId = {tableDefId}))
        """;
}
