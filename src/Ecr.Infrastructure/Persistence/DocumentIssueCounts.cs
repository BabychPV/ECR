// src/Ecr.Infrastructure/Persistence/DocumentIssueCounts.cs
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Issues of one document over the requested months.</summary>
/// <param name="Errors">Issues that block submission.</param>
/// <param name="Warnings">The other issues.</param>
internal readonly record struct DocumentIssueCount(int Errors, int Warnings)
{
    /// <summary>What the Issues panel shows as «Whole document».</summary>
    public int Total => Errors + Warnings;
}

/// <summary>
/// fx-doc-list-year-issue-counts: the ONE number «issues of a document» for the document list (table and board) and for the
/// counter «With issues» above it, for a month and for a year. It counts what the Issues panel counts
/// (<c>documentIssuesModel.ts</c>); the number of a year is the sum of its months.
/// </summary>
/// <remarks>
/// <para>
/// Counted: findings of the latest saved check of each month, and the current calculation problems: formula errors, rows a
/// methodology did not calculate, failed calculation steps. The rules of the panel, repeated here:
/// </para>
/// <list type="bullet">
/// <item>a formula error is counted from <c>calc.FormulaError</c>, not again from the saved check; cells that only wait for
/// another cell are not counted while the cell with the error is there, else once per source cell;</item>
/// <item>the short-lived gates of a check («recalculation is running») and the note «the check is out of date» are not issues;</item>
/// <item>rows skipped by the activity filter are not issues;</item>
/// <item>missing inputs of a submitted or approved sheet are not counted (P-1202-REQUIRED-SUBMITTED-NO-MARKS), and in the yearly
/// layout no finding of such a sheet;</item>
/// <item>a row with an empty required cell is counted once, as that cell; a failed step in a row with a formula error too;</item>
/// <item>nothing of a sheet that is excluded from the document is counted.</item>
/// </list>
/// <para>
/// Not counted, unlike in the panel: warnings about the source document (its month is empty, ambiguous, or changed after approval).
/// They are found per document from its results and cells, which a list of documents cannot afford.
/// </para>
/// <para>
/// ⛔ No reader here: the number covers the whole document. A reader who does not see all of it gets no number
/// (<c>DocumentSheetVisibility.For</c>, and the same condition in <c>DocumentListSummaryStore</c>).
/// </para>
/// <para>
/// One command for any number of documents. The findings themselves are not read: a check is saved with its counts at the end of the
/// text (<see cref="CheckIssueCounts"/>). Only a check saved before that, or with too many sheets for it, is counted from its findings.
/// </para>
/// </remarks>
internal static class DocumentIssueCounts
{
    private const string NotYearlyLocked = "NOT (st.IsLocked = 1 AND st.Layout = 1)";

    /// <summary>State of the original of sheet <c>k.s</c> of document <c>k.d</c> in month <c>k.p</c>; sheet 0 is the document.</summary>
    private const string SheetState = """
        LEFT JOIN cfg.SheetDef ks ON ks.Id = k.s
        LEFT JOIN cfg.TemplateVersion kv ON kv.Id = ks.TemplateVersionId
        CROSS APPLY (
            SELECT ISNULL(kv.Layout, 0) AS Layout,   -- 1: YearWithMonthColumns
                   CASE WHEN EXISTS (SELECT 1 FROM wf.ApprovalState a
                                     WHERE a.DocumentId = k.d AND a.SheetDefId = k.s AND a.PeriodKey = k.p
                                       AND a.SheetCopyId IS NULL AND a.Status IN (1, 2)) THEN 1 ELSE 0 END AS IsLocked,
                   CASE WHEN EXISTS (SELECT 1 FROM doc.DocumentSheet x
                                     JOIN cfg.SheetDef xs ON xs.Id = x.SheetDefId
                                     WHERE x.DocumentId = k.d AND x.IsIncluded = 0 AND x.CopyOfId IS NULL
                                       AND xs.Code = ks.Code) THEN 1 ELSE 0 END AS IsExcluded) st
        """;

    private const string Sql = $"""
        SET NOCOUNT ON;
        DECLARE @docs TABLE (d bigint NOT NULL PRIMARY KEY);
        INSERT INTO @docs (d) SELECT DISTINCT CAST(j.value AS bigint) FROM OPENJSON(@issueDocuments) j;
        IF @issueProjects IS NULL OR @issueProjects <> N'[]'
            INSERT INTO @docs (d)
            SELECT d.Id FROM doc.Document d
            WHERE (@issueProjects IS NULL OR d.ProjectId IN (SELECT CAST(j.value AS int) FROM OPENJSON(@issueProjects) j))
              AND NOT EXISTS (SELECT 1 FROM @docs x WHERE x.d = d.Id);

        -- The latest check of each document and month, and the counts at the end of its text.
        DECLARE @checks TABLE (d bigint NOT NULL, p int NOT NULL, id bigint NOT NULL, found int NOT NULL, PRIMARY KEY (d, p));
        INSERT INTO @checks (d, p, id, found)
        SELECT m.DocumentId, m.PeriodKey, latest.Id, latest.Found
        FROM (SELECT DISTINCT v.DocumentId, v.PeriodKey
              FROM @docs x
              JOIN wf.ValidationResult v ON v.DocumentId = x.d AND v.PeriodKey >= @issueFrom AND v.PeriodKey <= @issueTo) m
        CROSS APPLY (SELECT TOP (1) v.Id, v.ErrorCount + v.WarningCount + v.InfoCount AS Found
                     FROM wf.ValidationResult v
                     WHERE v.DocumentId = m.DocumentId AND v.PeriodKey = m.PeriodKey
                     ORDER BY v.RunAt DESC, v.Id DESC) latest;

        DECLARE @saved TABLE (
            d bigint NOT NULL, p int NOT NULL, id bigint NOT NULL, counts nvarchar(4000) COLLATE DATABASE_DEFAULT NULL, PRIMARY KEY (d, p));
        INSERT INTO @saved (d, p, id, counts)
        SELECT c.d, c.p, c.id, CASE WHEN f.at > 0 THEN SUBSTRING(e.tail, f.at, LEN(e.tail) - f.at) END
        FROM @checks c
        JOIN wf.ValidationResult v ON v.Id = c.id
        CROSS APPLY (SELECT CONVERT(nvarchar(4000), RIGHT(v.MessagesJson, 4000)) AS tail) e
        CROSS APPLY (SELECT CHARINDEX(@issueMarker, e.tail) AS at) f
        WHERE c.found > 0;

        DECLARE @sheets TABLE (d bigint NOT NULL, p int NOT NULL, s int NOT NULL, e int NOT NULL, w int NOT NULL, ie int NOT NULL, iw int NOT NULL);
        INSERT INTO @sheets (d, p, s, e, w, ie, iw)
        SELECT q.d, q.p, m.s, m.e, m.w, m.ie, m.iw
        FROM @saved q
        CROSS APPLY OPENJSON(q.counts, '$.IssueCounts.sheets') WITH (s int, e int, w int, ie int, iw int) m
        WHERE q.counts IS NOT NULL;

        -- A check without the counts: from its findings.
        DECLARE @findings TABLE (
            d bigint NOT NULL, p int NOT NULL, t int NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NULL,
            isError int NOT NULL, isInput int NOT NULL, isEmpty int NOT NULL);
        IF EXISTS (SELECT 1 FROM @saved WHERE counts IS NULL)
        BEGIN
            INSERT INTO @findings (d, p, t, r, isError, isInput, isEmpty)
            SELECT q.d, q.p, m.TableDefId, m.RowKey, CASE WHEN m.Severity = 2 THEN 1 ELSE 0 END,
                   CASE WHEN m.RuleCode = N'{CheckIssueCounts.EmptyRequiredInputRule}' THEN 1 ELSE 0 END,
                   CASE WHEN m.RowKey IS NOT NULL
                         AND m.RuleCode IN (N'{CheckIssueCounts.EmptyRequiredCellRule}', N'{CheckIssueCounts.EmptyRequiredInputRule}')
                        THEN 1 ELSE 0 END
            FROM @saved q
            JOIN wf.ValidationResult v ON v.Id = q.id
            CROSS APPLY OPENJSON(v.MessagesJson) WITH (
                Severity int '$.Severity', RuleCode nvarchar(max) '$.RuleCode', TableDefId int '$.TableDefId',
                RowKey nvarchar(100) '$.RowKey', MessageKey nvarchar(400) '$.MessageKey') m
            WHERE q.counts IS NULL
              AND m.TableDefId IS NOT NULL
              AND m.RuleCode NOT IN (N'{FormulaErrorIssues.RuleCode}', N'{SheetMonthState.OutdatedRuleCode}')
              AND (m.MessageKey IS NULL
                   OR m.MessageKey NOT IN (SELECT g.value COLLATE DATABASE_DEFAULT FROM OPENJSON(@issueShortLivedGates) g));

            INSERT INTO @sheets (d, p, s, e, w, ie, iw)
            SELECT f.d, f.p, ISNULL(t.SheetDefId, 0), SUM(f.isError), SUM(1 - f.isError),
                   SUM(f.isInput * f.isError), SUM(f.isInput * (1 - f.isError))
            FROM @findings f
            LEFT JOIN cfg.TableDef t ON t.Id = f.t
            GROUP BY f.d, f.p, ISNULL(t.SheetDefId, 0);
        END;

        DECLARE @problems TABLE (
            d bigint NOT NULL, p int NOT NULL, t int NOT NULL, copy bigint NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
            kind nvarchar(32) COLLATE DATABASE_DEFAULT NOT NULL, INDEX ix (d, p, t));
        INSERT INTO @problems (d, p, t, copy, r, kind)
        SELECT DISTINCT q.DocumentId, q.PeriodKey, q.TableDefId, ISNULL(q.SheetCopyId, 0), q.RowKey,
               CASE WHEN q.Kind IN (N'{CalculationIssue.StepErrorKind}', N'{CalculationIssue.MissingInputsKind}',
                                    N'{CalculationIssue.CategoryRuleRejectedKind}')
                    THEN q.Kind ELSE N'{CalculationIssue.NoMatchingRuleKind}' END
        FROM @docs x
        JOIN calc.CalculationIssue q ON q.DocumentId = x.d AND q.PeriodKey >= @issueFrom AND q.PeriodKey <= @issueTo
        JOIN cfg.TableDef t ON t.Id = q.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        WHERE q.Kind <> N'{CalculationIssue.RowInactiveKind}'
          AND (q.Kind <> N'{CalculationIssue.MissingInputsKind}'
               OR NOT EXISTS (SELECT 1 FROM wf.ApprovalState a
                              WHERE a.DocumentId = q.DocumentId AND a.SheetDefId = s.Id AND a.PeriodKey = q.PeriodKey
                                AND ISNULL(a.SheetCopyId, 0) = ISNULL(q.SheetCopyId, 0) AND a.Status IN (1, 2)))
          AND NOT EXISTS (SELECT 1 FROM doc.DocumentSheet h
                          JOIN cfg.SheetDef hs ON hs.Id = h.SheetDefId
                          WHERE h.DocumentId = q.DocumentId AND h.IsIncluded = 0
                            AND ((q.SheetCopyId IS NULL AND h.CopyOfId IS NULL AND hs.Code = s.Code) OR h.Id = q.SheetCopyId));

        -- Rows with an empty required cell: only for months that have a calculation problem such a row can explain.
        DECLARE @required TABLE (
            d bigint NOT NULL, p int NOT NULL, t int NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, INDEX ix (d, p, t));
        INSERT INTO @required (d, p, t, r)
        SELECT k.d, k.p, k.t, k.r
        FROM (SELECT q.d, q.p, m.t, m.r, m.i, t.SheetDefId AS s
              FROM @saved q
              JOIN wf.ValidationResult v ON v.Id = q.id
              CROSS APPLY (SELECT CAST(JSON_VALUE(q.counts, '$.IssueCounts.rows') AS int) AS size) z
              CROSS APPLY OPENJSON(
                  SUBSTRING(v.MessagesJson, DATALENGTH(v.MessagesJson) / 2 - DATALENGTH(q.counts) / 2 - 1 - z.size, z.size),
                  '$.IssueRows') WITH (t int, r nvarchar(100), i int) m
              JOIN cfg.TableDef t ON t.Id = m.t
              WHERE q.counts IS NOT NULL
                AND EXISTS (SELECT 1 FROM @problems o
                            WHERE o.d = q.d AND o.p = q.p AND o.copy = 0 AND o.kind <> N'{CalculationIssue.StepErrorKind}')
              UNION ALL
              SELECT f.d, f.p, f.t, f.r, f.isInput, t.SheetDefId
              FROM @findings f
              JOIN cfg.TableDef t ON t.Id = f.t
              WHERE f.isEmpty = 1) k
        {SheetState}
        WHERE {NotYearlyLocked} AND NOT (st.IsLocked = 1 AND k.i = 1);

        DECLARE @errors TABLE (
            d bigint NOT NULL, p int NOT NULL, copy bigint NOT NULL, t int NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
            c int NOT NULL, isRoot bit NOT NULL,
            sp int NULL, st int NULL, sr nvarchar(100) COLLATE DATABASE_DEFAULT NULL, sc int NULL, INDEX ix (d, p, t));
        INSERT INTO @errors (d, p, copy, t, r, c, isRoot, sp, st, sr, sc)
        SELECT e.DocumentId, e.PeriodKey, ISNULL(e.SheetCopyId, 0), e.TableDefId, e.RowKey, e.ColumnDefId,
               CASE WHEN e.Kind = N'{FormulaError.ErrorKind}' THEN 1 ELSE 0 END,
               ISNULL(e.SourcePeriodKey, e.PeriodKey), ISNULL(e.SourceTableDefId, 0), ISNULL(e.SourceRowKey, N''), ISNULL(e.SourceColumnDefId, 0)
        FROM @docs x
        JOIN calc.FormulaError e ON e.DocumentId = x.d AND e.PeriodKey >= @issueFrom AND e.PeriodKey <= @issueTo
        JOIN doc.TableRow r ON r.PeriodKey = e.PeriodKey AND r.Id = e.TableRowId AND r.IsDeleted = 0
        JOIN cfg.TableDef t ON t.Id = e.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        WHERE NOT EXISTS (SELECT 1 FROM doc.DocumentSheet h
                          JOIN cfg.SheetDef hs ON hs.Id = h.SheetDefId
                          WHERE h.DocumentId = e.DocumentId AND h.IsIncluded = 0
                            AND ((e.SheetCopyId IS NULL AND h.CopyOfId IS NULL AND hs.Code = s.Code) OR h.Id = e.SheetCopyId));

        SELECT n.d AS DocumentId, SUM(n.errors) AS Errors, SUM(n.warnings) AS Warnings
        FROM (
            SELECT c.d, 0 AS errors, 0 AS warnings FROM @checks c
            UNION ALL
            SELECT k.d, k.e - CASE WHEN st.IsLocked = 1 THEN k.ie ELSE 0 END, k.w - CASE WHEN st.IsLocked = 1 THEN k.iw ELSE 0 END
            FROM @sheets k
            {SheetState}
            WHERE {NotYearlyLocked} AND st.IsExcluded = 0
            UNION ALL
            SELECT e.d, 1, 0 FROM @errors e WHERE e.isRoot = 1
            UNION ALL
            SELECT w.d, 1, 0
            FROM (SELECT DISTINCT e.d, e.p, e.copy, e.sp, e.st, e.sr, e.sc FROM @errors e WHERE e.isRoot = 0) w
            WHERE NOT EXISTS (SELECT 1 FROM @errors root
                              WHERE root.isRoot = 1 AND root.d = w.d AND root.p = w.p AND root.copy = w.copy
                                AND root.p = w.sp AND root.t = w.st AND root.r = w.sr AND root.c = w.sc)
            UNION ALL
            SELECT i.d, CASE WHEN i.kind = N'{CalculationIssue.StepErrorKind}' THEN 1 ELSE 0 END,
                   CASE WHEN i.kind = N'{CalculationIssue.StepErrorKind}' THEN 0 ELSE 1 END
            FROM @problems i
            WHERE (i.kind <> N'{CalculationIssue.StepErrorKind}'
                   OR NOT EXISTS (SELECT 1 FROM @errors e
                                  WHERE e.isRoot = 1 AND e.d = i.d AND e.p = i.p AND e.t = i.t AND e.copy = i.copy AND e.r = i.r))
              AND (i.kind = N'{CalculationIssue.StepErrorKind}' OR i.copy <> 0
                   OR NOT EXISTS (SELECT 1 FROM @required f WHERE f.d = i.d AND f.p = i.p AND f.t = i.t AND f.r = i.r))
        ) n
        GROUP BY n.d;
        """;

    /// <summary>
    /// Issues of the given documents. A document that is not in the answer was never checked in these months and has no
    /// calculation problem: «not known», which is not zero.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentIds">Documents of the page.</param>
    /// <param name="months">Month or year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyDictionary<long, DocumentIssueCount>> OfDocumentsAsync(
        EcrDbContext db, IReadOnlyCollection<long> documentIds, IssueMonths months, CancellationToken ct)
        => documentIds.Count == 0
            ? new Dictionary<long, DocumentIssueCount>()
            : await ReadAsync(db, documentIds, projectIds: [], months, ct).ConfigureAwait(false);

    /// <summary>
    /// Documents with at least one issue, as JSON for the summary query. Only documents of the reader's projects are counted; the finer
    /// limits (hidden sheets, a limited role) are applied by the summary query.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="projectIds">Projects of the reader; <c>null</c> — all.</param>
    /// <param name="documentIds">Documents opened to the reader outside those projects.</param>
    /// <param name="months">Month or year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<string> WithIssuesJsonAsync(
        EcrDbContext db, IReadOnlyCollection<int>? projectIds, IReadOnlyCollection<long> documentIds, IssueMonths months,
        CancellationToken ct)
        => JsonSerializer.Serialize(
            (await ReadAsync(db, documentIds, projectIds, months, ct).ConfigureAwait(false))
                .Where(d => d.Value.Total > 0)
                .Select(d => d.Key)
                .Order());

    private static async Task<IReadOnlyDictionary<long, DocumentIssueCount>> ReadAsync(
        EcrDbContext db, IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int>? projectIds, IssueMonths months,
        CancellationToken ct)
    {
        // Not composed (ToListAsync): a batch with table variables cannot be a subquery.
        var rows = await db.Database
            .SqlQueryRaw<Row>(
                Sql,
                Text("@issueDocuments", JsonSerializer.Serialize(documentIds)),
                Text("@issueProjects", projectIds is null ? null : JsonSerializer.Serialize(projectIds)),
                new SqlParameter("@issueFrom", months.From),
                new SqlParameter("@issueTo", months.To),
                Text("@issueMarker", CheckIssueCounts.CountsMarker),
                Text("@issueShortLivedGates", JsonSerializer.Serialize(SheetMonthState.ShortLivedGateKeys)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.ToDictionary(r => r.DocumentId, r => new DocumentIssueCount(r.Errors, r.Warnings));
    }

    private static SqlParameter Text(string name, string? value)
        => new(name, System.Data.SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value };

    /// <summary>Row of the query; the column names are the property names.</summary>
    public sealed record Row(long DocumentId, int Errors, int Warnings);
}

/// <summary>Months whose issues are counted, both ends included.</summary>
/// <param name="From">First period key.</param>
/// <param name="To">Last period key.</param>
internal readonly record struct IssueMonths(int From, int To)
{
    /// <summary>One month.</summary>
    public static IssueMonths Month(int periodKey) => new(periodKey, periodKey);

    /// <summary>All months of a year.</summary>
    public static IssueMonths Year(int year) => new((year * 100) + 1, (year * 100) + 99);
}
