// src/Ecr.Infrastructure/Persistence/DocumentIssueCounts.cs
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Issues of one document over the requested months.</summary>
/// <param name="Errors">Issues that block submission.</param>
/// <param name="Warnings">The other issues.</param>
/// <param name="AtLeast">There may be more: a month was not checked since its source document or its results changed.</param>
internal readonly record struct DocumentIssueCount(int Errors, int Warnings, bool AtLeast = false)
{
    /// <summary>What the Issues panel shows as «Whole document».</summary>
    public int Total => Errors + Warnings;
}

/// <summary>
/// fx-doc-list-year-issue-counts: the ONE number «issues of a document» for the document list (table and board) and for the
/// counter «With issues» above it, for a month and for a year. It counts what the Issues panel counts
/// (<c>documentIssuesModel.ts</c>); the number of a year is the sum of its months, with the numbers shared by the year counted once.
/// </summary>
/// <remarks>
/// <para>
/// Counted: findings of the latest saved check of each month, and the current calculation problems: formula errors, rows a
/// methodology did not calculate, failed calculation steps. The rules of the panel, repeated here:
/// </para>
/// <list type="bullet">
/// <item>a formula error is counted from <c>calc.FormulaError</c>, not again from the saved check; cells that only wait for
/// another cell are not counted while the cell with the error is there, else once per source cell;</item>
/// <item>a number of an approved month that would be another one today (<see cref="FormulaError.ApprovedCode"/>), or that it never had (<see cref="FormulaError.NotCalculatedCode"/>), or that all months share (<see cref="FormulaError.YearApprovedCode"/>), is a warning, one for each cell;</item>
/// <item>the short-lived gates of a check («recalculation is running») and the note «the check is out of date» are not issues;</item>
/// <item>rows skipped by the activity filter are not issues;</item>
/// <item>missing inputs of a submitted or approved sheet are not counted (P-1202-REQUIRED-SUBMITTED-NO-MARKS), and in the yearly
/// layout no finding of such a sheet;</item>
/// <item>a row with an empty required cell is counted once, as that cell; a failed step in a row with a formula error too;</item>
/// <item>a value of a source that waits for an approved month is one warning, unless a person has decided to leave the approved one;
/// one that did not come two days after the reopening too;</item>
/// <item>nothing of a sheet that is excluded from the document is counted.</item>
/// </list>
/// <para>
/// Issues of the source document come from <see cref="DocumentSourceNotes"/>, read once for the whole list: a month of the source that
/// is not approved, or no source at all, is counted as it is now; an empty or ambiguous month is counted by the check of the document
/// (<see cref="CheckSourceNote"/>). Where that check is older than the source or the results, these issues are counted anew
/// (<see cref="SourceNotesRecount"/>); what it cannot count stays <see cref="DocumentIssueCount.AtLeast"/>.
/// A source changed after the approval is not counted here: the list row marks it itself.
/// </para>
/// <para>
/// ⛔ No reader here: the number covers the whole document. A reader who does not see all of it gets no number
/// (<c>DocumentSheetVisibility.For</c>, and the same condition in <c>DocumentListSummaryStore</c>).
/// </para>
/// <para>
/// One command for any number of documents, and the same number of commands for their sources, counted anew or not. The findings themselves are not
/// read: a check is saved with its counts at the start of its text (<see cref="CheckIssueCounts"/>). Only a check saved before that, or with too many sheets for it, is counted from its findings.
/// </para>
/// </remarks>
internal static class DocumentIssueCounts
{
    /// <summary>
    /// Waiting values of the document <c>x.d</c> nobody has decided about, by blockers: <c>total</c> and those not seen for long (<c>old</c>).
    /// Read from <c>IX_WaitingCellValue_Undecided</c> alone, in the order of the grouping; a value a person has left is not in it.
    /// </summary>
    private const string WaitingGroups = """
        SELECT w.BlockersHash AS h, COUNT(*) AS total,
               SUM(CASE WHEN w.LastSeenAt < DATEADD(SECOND, -@issueWriteWithin, @now) THEN 1 ELSE 0 END) AS old
        FROM ext.WaitingCellValue w WITH (FORCESEEK, INDEX(IX_WaitingCellValue_Undecided))
        WHERE w.DocumentId = x.d AND w.LeftAt IS NULL AND w.PeriodKey >= @yearFrom AND w.PeriodKey <= @yearTo
          AND CASE WHEN NOT EXISTS (SELECT 1 FROM @excludedTables h WHERE h.d = w.DocumentId AND h.t = w.TableDefId) THEN 1
                   -- Only here is the copy of the instance asked for.
                   WHEN EXISTS (SELECT 1 FROM doc.TableInstance i
                                JOIN @excludedTables h ON h.d = w.DocumentId AND h.t = w.TableDefId AND h.copy = ISNULL(i.SheetCopyId, 0)
                                WHERE i.PeriodKey = w.PeriodKey AND i.Id = w.TableInstanceId) THEN 0
                   ELSE 1 END = 1
        GROUP BY w.BlockersHash
        """;

    private static readonly string Sql = $"""
        SET NOCOUNT ON;
        DECLARE @docs TABLE (d bigint NOT NULL PRIMARY KEY, j int NOT NULL, t int NULL);
        INSERT INTO @docs (d, j, t)
        SELECT d.Id, d.ProjectId, d.TemplateId
        FROM (SELECT DISTINCT CAST(j.value AS bigint) AS id FROM OPENJSON(@issueDocuments) j) x
        JOIN doc.Document d WITH (FORCESEEK(PK_Document (Id))) ON d.Id = x.id;
        IF @issueProjects IS NULL OR @issueProjects <> N'[]'
            INSERT INTO @docs (d, j, t)
            SELECT d.Id, d.ProjectId, d.TemplateId FROM doc.Document d
            WHERE (@issueProjects IS NULL OR d.ProjectId IN (SELECT CAST(j.value AS int) FROM OPENJSON(@issueProjects) j))
              AND NOT EXISTS (SELECT 1 FROM @docs x WHERE x.d = d.Id);

        -- The latest check of each document and month.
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

        -- Months of documents that read a source document, with what is wrong with the source.
        DECLARE @notes TABLE (j int NOT NULL, t int NULL, p int NOT NULL, na int NOT NULL, ms int NOT NULL,
                              st nvarchar(64) COLLATE DATABASE_DEFAULT NULL, d bigint NULL, INDEX ix CLUSTERED (j, p));
        INSERT INTO @notes (j, t, p, na, ms, st, d)
        SELECT k.j, k.t, k.p, k.na, k.ms, k.st, k.d
        FROM OPENJSON(@issueSources) WITH (j int, t int, p int, na int, ms int, st nvarchar(64), d bigint) k;
        DECLARE @sources TABLE (d bigint NOT NULL, j int NOT NULL, p int NOT NULL, na int NOT NULL, ms int NOT NULL,
                                st nvarchar(64) COLLATE DATABASE_DEFAULT NULL, PRIMARY KEY (d, p));
        INSERT INTO @sources (d, j, p, na, ms, st)
        SELECT x.d, x.j, k.p, k.na, k.ms, k.st
        FROM @docs x
        JOIN @notes k ON k.j = x.j AND (k.t = x.t OR (k.t IS NULL AND x.t IS NULL))
        WHERE k.d IS NULL;
        -- A document whose approval reads a source of its own.
        UPDATE k SET ms = 1 FROM @notes o JOIN @sources k ON k.d = o.d AND k.p = o.p WHERE o.d IS NOT NULL;
        -- An approved month of the document does not wait for the source any more.
        UPDATE k SET na = 0 FROM @sources k
        WHERE k.na > 0
          AND EXISTS (SELECT 1 FROM wf.ApprovalState a WHERE a.DocumentId = k.d AND a.PeriodKey = k.p AND a.SheetCopyId IS NULL)
          AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState a
                          WHERE a.DocumentId = k.d AND a.PeriodKey = k.p AND a.SheetCopyId IS NULL AND a.Status <> @issueApproved);

        -- Its counts are at the start of its text: only the start is read, once.
        DECLARE @heads TABLE (d bigint NOT NULL, p int NOT NULL, id bigint NOT NULL, head nvarchar(4000) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (d, p));
        INSERT INTO @heads (d, p, id, head)
        SELECT c.d, c.p, c.id, CAST(v.MessagesJson AS nvarchar(4000))
        FROM @checks c
        JOIN wf.ValidationResult v ON v.Id = c.id
        WHERE c.found > 0 OR @issueSources <> N'[]';
        DECLARE @saved TABLE (
            d bigint NOT NULL, p int NOT NULL, id bigint NOT NULL, counts nvarchar(4000) COLLATE DATABASE_DEFAULT NULL,
            rowsAt int NOT NULL, PRIMARY KEY (d, p));
        INSERT INTO @saved (d, p, id, counts, rowsAt)
        SELECT e.d, e.p, e.id,
               -- The first version also counted the gates about the source, which are read live now: where there is a source, the
               -- findings are counted instead, until the next check of the month.
               CASE WHEN f.at > 0
                     AND (LEFT(e.head, LEN(@issueSavedStart) + 1) = N'[' + @issueSavedStart
                          OR NOT EXISTS (SELECT 1 FROM @sources k WHERE k.d = e.d AND k.p = e.p))
                    THEN SUBSTRING(e.head, 2, f.at - 2) END,
               f.at + 1
        FROM @heads e
        CROSS APPLY (SELECT CASE WHEN LEFT(e.head, LEN(@issueCountsMarker) + 1) = N'[' + @issueCountsMarker
                                 THEN CHARINDEX(N',' + @issueRowsMarker, e.head) ELSE 0 END AS at) f;

        DECLARE @sheets TABLE (d bigint NOT NULL, p int NOT NULL, s int NOT NULL, e int NOT NULL, w int NOT NULL, ie int NOT NULL, iw int NOT NULL,
                               se int NOT NULL, sw int NOT NULL, PRIMARY KEY (d, p, s));   -- se, sw: of them numbers shared by the year
        INSERT INTO @sheets (d, p, s, e, w, ie, iw, se, sw)
        SELECT q.d, q.p, m.s, m.e, m.w, m.ie, m.iw, ISNULL(m.se, 0), ISNULL(m.sw, 0)
        FROM @saved q
        CROSS APPLY OPENJSON(q.counts, '$.IssueCounts.sheets') WITH (s int, e int, w int, ie int, iw int, se int, sw int) m
        WHERE q.counts IS NOT NULL;

        -- A check without the counts: from its findings.
        DECLARE @findings TABLE (
            d bigint NOT NULL, p int NOT NULL, t int NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NULL,
            isError int NOT NULL, isInput int NOT NULL, isEmpty int NOT NULL, isShared int NOT NULL);
        IF EXISTS (SELECT 1 FROM @saved s JOIN @checks c ON c.id = s.id WHERE s.counts IS NULL AND c.found > 0)
        BEGIN
            INSERT INTO @findings (d, p, t, r, isError, isInput, isEmpty, isShared)
            SELECT q.d, q.p, m.TableDefId, m.RowKey, CASE WHEN m.Severity = 2 THEN 1 ELSE 0 END,
                   CASE WHEN m.RuleCode = N'{CheckIssueCounts.EmptyRequiredInputRule}' THEN 1 ELSE 0 END,
                   CASE WHEN m.RowKey IS NOT NULL
                         AND m.RuleCode IN (N'{CheckIssueCounts.EmptyRequiredCellRule}', N'{CheckIssueCounts.EmptyRequiredInputRule}')
                        THEN 1 ELSE 0 END,
                   CASE WHEN m.Shared IS NULL THEN 0 ELSE 1 END
            FROM @saved q
            JOIN wf.ValidationResult v ON v.Id = q.id
            CROSS APPLY OPENJSON(v.MessagesJson) WITH (
                Severity int '$.Severity', RuleCode nvarchar(max) '$.RuleCode', TableDefId int '$.TableDefId',
                RowKey nvarchar(100) '$.RowKey', MessageKey nvarchar(400) '$.MessageKey',
                Shared nvarchar(20) '$.Params.{UnitLimitIssues.SharedParameter}') m
            WHERE q.counts IS NULL
              AND m.TableDefId IS NOT NULL
              AND m.RuleCode NOT IN (N'{FormulaErrorIssues.RuleCode}', N'{SheetMonthState.OutdatedRuleCode}')
              AND (m.MessageKey IS NULL
                   OR m.MessageKey NOT IN (SELECT g.value COLLATE DATABASE_DEFAULT FROM OPENJSON(@issueShortLivedGates) g));

            INSERT INTO @sheets (d, p, s, e, w, ie, iw, se, sw)
            SELECT f.d, f.p, ISNULL(t.SheetDefId, 0), SUM(f.isError), SUM(1 - f.isError),
                   SUM(f.isInput * f.isError), SUM(f.isInput * (1 - f.isError)), SUM(f.isShared * f.isError), SUM(f.isShared * (1 - f.isError))
            FROM @findings f
            LEFT JOIN cfg.TableDef t ON t.Id = f.t
            GROUP BY f.d, f.p, ISNULL(t.SheetDefId, 0);
        END;

        -- Sheets that are excluded from their document (copy 0: the original); usually none.
        DECLARE @excluded TABLE (d bigint NOT NULL, code nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, copy bigint NOT NULL, PRIMARY KEY (d, code, copy));
        INSERT INTO @excluded (d, code, copy)
        SELECT DISTINCT h.DocumentId, hs.Code, CASE WHEN h.CopyOfId IS NULL THEN 0 ELSE h.Id END
        FROM @docs x
        JOIN doc.DocumentSheet h ON h.DocumentId = x.d AND h.IsIncluded = 0
        JOIN cfg.SheetDef hs ON hs.Id = h.SheetDefId;

        DECLARE @problems TABLE (
            d bigint NOT NULL, p int NOT NULL, t int NOT NULL, copy bigint NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
            kind nvarchar(32) COLLATE DATABASE_DEFAULT NOT NULL, s int NOT NULL, PRIMARY KEY (d, p, t, copy, r, kind));
        INSERT INTO @problems (d, p, t, copy, r, kind, s)
        SELECT DISTINCT q.DocumentId, q.PeriodKey, q.TableDefId, ISNULL(q.SheetCopyId, 0),
               -- held: one per column; a wrong gas composition: one for each
               CASE WHEN q.Kind IN (N'{CalculationIssue.YearResultHeldKind}', N'{CalculationIssue.CompositionSumKind}') THEN q.StepCode ELSE q.RowKey END,
               CASE WHEN q.Kind IN (N'{CalculationIssue.StepErrorKind}', N'{CalculationIssue.MissingInputsKind}',
                                    N'{CalculationIssue.CategoryRuleRejectedKind}', N'{CalculationIssue.YearResultHeldKind}',
                                    N'{CalculationIssue.CompositionSumKind}')
                    THEN q.Kind ELSE N'{CalculationIssue.NoMatchingRuleKind}' END, s.Id
        FROM @docs x
        JOIN calc.CalculationIssue q ON q.DocumentId = x.d AND q.PeriodKey >= @issueFrom AND q.PeriodKey <= @issueTo
        JOIN cfg.TableDef t ON t.Id = q.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        WHERE q.Kind <> N'{CalculationIssue.RowInactiveKind}'
          AND NOT EXISTS (SELECT 1 FROM @excluded h WHERE h.d = q.DocumentId AND h.code = s.Code AND h.copy = ISNULL(q.SheetCopyId, 0));

        -- A wrong gas composition is one of a month, whatever the number of its tables and copies that read it.
        DELETE o FROM @problems o
        WHERE o.kind = N'{CalculationIssue.CompositionSumKind}'
          AND EXISTS (SELECT 1 FROM @problems y
                      WHERE y.d = o.d AND y.p = o.p AND y.kind = o.kind AND y.r = o.r AND (y.t < o.t OR (y.t = o.t AND y.copy < o.copy)));

        -- Sheets whose first month of the year is approved: what is worked out there stays as it is.
        DECLARE @lateFrom int = @issueFrom, @lateTo int = @issueTo, @calculated tinyint = {(int)CellDataType.Calculated};
        DECLARE @approved TABLE (Id bigint NOT NULL, DocumentId bigint NOT NULL, SheetDefId int NOT NULL, PeriodKey int NOT NULL, j int NOT NULL, ApprovedRowMark bigint NULL,
                                 ApprovedAt datetime2(3) NULL, SheetCopyId bigint NULL, PRIMARY KEY (DocumentId, PeriodKey, SheetDefId));   -- copy: NULL, asked by ApprovedNumbersMoment
        INSERT INTO @approved (Id, DocumentId, SheetDefId, PeriodKey, j, ApprovedRowMark, ApprovedAt, SheetCopyId)
        SELECT a.Id, a.DocumentId, a.SheetDefId, a.PeriodKey, x.j, a.ApprovedRowMark, a.ApprovedAt, a.SheetCopyId
        FROM @docs x
        {OutdatedYearResults.ApprovalsSql};

        -- Results of the year kept there although their inputs changed since: one per column.
        INSERT INTO @problems (d, p, t, copy, r, kind, s)
        SELECT DISTINCT a.DocumentId, a.PeriodKey, t.Id, 0, c.Code, N'{ICalculationIssueStore.YearResultOutdated}', a.SheetDefId
        FROM @approved a
        CROSS APPLY (SELECT a.j) x
        {OutdatedYearResults.ColumnsSql}
          AND NOT EXISTS (SELECT 1 FROM @excluded h WHERE h.d = a.DocumentId AND h.copy = 0
                                AND h.code = (SELECT s.Code FROM cfg.SheetDef s WHERE s.Id = a.SheetDefId));

        -- Documents with rows or columns added after that approval: the columns without a result are counted by LateRowYearResults.
        DECLARE @late TABLE (d bigint NOT NULL PRIMARY KEY);
        INSERT INTO @late (d)
        SELECT DISTINCT a.DocumentId
        FROM @approved a
        {LateRowYearResults.ApprovedBeforeRowsSql};

        -- Submitted or approved, once per sheet and month that has something to count.
        DECLARE @locked TABLE (d bigint NOT NULL, p int NOT NULL, s int NOT NULL, copy bigint NOT NULL, yearly bit NOT NULL, PRIMARY KEY (d, p, s, copy));
        INSERT INTO @locked (d, p, s, copy, yearly)
        SELECT k.d, k.p, k.s, k.copy, CASE WHEN tv.Layout = 1 THEN 1 ELSE 0 END   -- 1: YearWithMonthColumns
        FROM (SELECT f.d, f.p, f.s, CAST(0 AS bigint) AS copy FROM @sheets f WHERE f.s <> 0
              UNION
              SELECT o.d, o.p, o.s, o.copy FROM @problems o) k
        JOIN cfg.SheetDef s ON s.Id = k.s
        JOIN cfg.TemplateVersion tv ON tv.Id = s.TemplateVersionId
        WHERE EXISTS (SELECT 1 FROM wf.ApprovalState a
                      WHERE a.DocumentId = k.d AND a.SheetDefId = k.s AND a.PeriodKey = k.p
                        AND ((k.copy = 0 AND a.SheetCopyId IS NULL) OR a.SheetCopyId = k.copy) AND a.Status IN (1, 2));

        DELETE o FROM @problems o
        WHERE o.kind = N'{CalculationIssue.MissingInputsKind}'
          AND EXISTS (SELECT 1 FROM @locked l WHERE l.d = o.d AND l.p = o.p AND l.s = o.s AND l.copy = o.copy);

        -- A problem of a row with an empty required cell is counted as that cell. The row is looked up in the text of the rows
        -- ("i":1 — only inputs of methodologies are empty in it); parsing all the rows costs far more than looking a few up.
        -- Whether a document has any issue at all (@issueExact = 0) does not depend on this: that cell is an issue itself.
        DECLARE @rows TABLE (d bigint NOT NULL, p int NOT NULL, txt nvarchar(max) COLLATE Latin1_General_BIN2 NOT NULL, PRIMARY KEY (d, p));
        IF @issueExact = 1
        BEGIN
            INSERT INTO @rows (d, p, txt)
            SELECT q.d, q.p, SUBSTRING(v.MessagesJson, q.rowsAt, CAST(JSON_VALUE(q.counts, '$.IssueCounts.rows') AS int))
            FROM @saved q
            JOIN wf.ValidationResult v ON v.Id = q.id
            WHERE q.counts IS NOT NULL AND CAST(JSON_VALUE(q.counts, '$.IssueCounts.rows') AS int) > LEN(@issueRowsMarker) + 3
              AND EXISTS (SELECT 1 FROM @problems y
                          WHERE y.d = q.d AND y.p = q.p AND y.copy = 0 AND y.kind NOT IN (N'{CalculationIssue.StepErrorKind}', N'{CalculationIssue.CompositionSumKind}', N'{CalculationIssue.YearResultHeldKind}', N'{ICalculationIssueStore.YearResultMissing}', N'{ICalculationIssueStore.YearResultOutdated}'));
            DELETE o FROM @problems o
            JOIN @rows q ON q.d = o.d AND q.p = o.p
            CROSS APPLY (SELECT CONCAT(N'"t":', o.t, N',"r":"', REPLACE(STRING_ESCAPE(o.r, 'json'), N'\/', N'/'), N'","i":')
                                COLLATE Latin1_General_BIN2 AS txt) k
            CROSS APPLY (SELECT CHARINDEX(k.txt, q.txt) AS at) f
            WHERE o.copy = 0 AND o.kind NOT IN (N'{CalculationIssue.StepErrorKind}', N'{CalculationIssue.CompositionSumKind}', N'{CalculationIssue.YearResultHeldKind}', N'{ICalculationIssueStore.YearResultMissing}', N'{ICalculationIssueStore.YearResultOutdated}') AND f.at > 0
              AND NOT EXISTS (SELECT 1 FROM @locked l
                              WHERE l.d = o.d AND l.p = o.p AND l.s = o.s AND l.copy = 0
                                AND (l.yearly = 1 OR SUBSTRING(q.txt, f.at + LEN(k.txt), 1) = N'1'));
            IF EXISTS (SELECT 1 FROM @findings)
                DELETE o FROM @problems o
                JOIN @findings n ON n.isEmpty = 1 AND n.d = o.d AND n.p = o.p AND n.t = o.t AND n.r = o.r
                WHERE o.copy = 0 AND o.kind NOT IN (N'{CalculationIssue.StepErrorKind}', N'{CalculationIssue.CompositionSumKind}', N'{CalculationIssue.YearResultHeldKind}', N'{ICalculationIssueStore.YearResultMissing}', N'{ICalculationIssueStore.YearResultOutdated}')
                  AND NOT EXISTS (SELECT 1 FROM @locked l
                                  WHERE l.d = o.d AND l.p = o.p AND l.s = o.s AND l.copy = 0 AND (l.yearly = 1 OR n.isInput = 1));
        END;

        DECLARE @errors TABLE (
            d bigint NOT NULL, p int NOT NULL, copy bigint NOT NULL, t int NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
            c int NOT NULL, isRoot bit NOT NULL, isMark bit NOT NULL,
            sp int NULL, st int NULL, sr nvarchar(100) COLLATE DATABASE_DEFAULT NULL, sc int NULL, INDEX ix (d, p, t));
        INSERT INTO @errors (d, p, copy, t, r, c, isRoot, isMark, sp, st, sr, sc)
        SELECT e.DocumentId, e.PeriodKey, ISNULL(e.SheetCopyId, 0), e.TableDefId, e.RowKey, e.ColumnDefId,
               CASE WHEN e.Kind = N'{FormulaError.ErrorKind}' THEN 1 ELSE 0 END,
               CASE WHEN e.ErrorCode IN (N'{FormulaError.ApprovedCode}', N'{FormulaError.NotCalculatedCode}', N'{FormulaError.YearApprovedCode}') THEN 1 ELSE 0 END,
               ISNULL(e.SourcePeriodKey, e.PeriodKey), ISNULL(e.SourceTableDefId, 0), ISNULL(e.SourceRowKey, N''), ISNULL(e.SourceColumnDefId, 0)
        FROM @docs x
        JOIN calc.FormulaError e ON e.DocumentId = x.d AND e.PeriodKey >= @issueFrom AND e.PeriodKey <= @issueTo
        JOIN doc.TableRow r ON r.PeriodKey = e.PeriodKey AND r.Id = e.TableRowId AND r.IsDeleted = 0
        JOIN cfg.TableDef t ON t.Id = e.TableDefId
        JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
        WHERE NOT EXISTS (SELECT 1 FROM @excluded h WHERE h.d = e.DocumentId AND h.code = s.Code AND h.copy = ISNULL(e.SheetCopyId, 0));

        -- Values of sources that wait for approved months, by the rules of WaitingValueIssue: counted while they wait and nobody has left the
        -- approved value, or when they did not come in time after the reopening (a decision ends when the approved value is another, see
        -- IWaitingValueStore.EndDecisionsAsync). A value of the whole year is stored in another month of it
        -- than the ones that hold it back, so the year is read. The price follows the documents: one range of an index for the values
        -- and one for the states of a document.
        DECLARE @now datetime2(3) = SYSUTCDATETIME(), @yearFrom int = @issueFrom / 100 * 100, @yearTo int = @issueTo / 100 * 100 + 99;
        DECLARE @excludedTables TABLE (d bigint NOT NULL, t int NOT NULL, copy bigint NOT NULL, PRIMARY KEY (d, t, copy));
        INSERT INTO @excludedTables (d, t, copy)
        SELECT DISTINCT h.d, ht.Id, h.copy
        FROM @excluded h
        JOIN cfg.SheetDef hs ON hs.Code = h.code
        JOIN cfg.TableDef ht ON ht.SheetDefId = hs.Id
        WHERE EXISTS (SELECT 1 FROM ext.WaitingCellValue w WHERE w.DocumentId = h.d AND w.TableDefId = ht.Id);
        DECLARE @noApproval TABLE (d bigint NOT NULL, p int NOT NULL, PRIMARY KEY (d, p));
        DECLARE @waiting TABLE (d bigint NOT NULL, n int NOT NULL);
        IF EXISTS (SELECT 1 FROM @docs x WHERE EXISTS (SELECT 1 FROM ext.WaitingCellValue w WHERE w.DocumentId = x.d AND w.LeftAt IS NULL))
        BEGIN
            -- Months whose version of the template has no approval (WorkflowMode 1): a state left there holds nothing back. The version of a month
            -- is a function: asked once per document and month, and only where the project has a template with such a version.
            IF EXISTS (SELECT 1 FROM cfg.TemplateVersion nt WHERE nt.WorkflowMode = 1)
                INSERT INTO @noApproval (d, p)
                SELECT m.d, m.PeriodKey
                FROM (SELECT DISTINCT x.d, x.j, x.t, a.PeriodKey
                      FROM (SELECT z.d, z.j, z.t FROM @docs z
                            WHERE z.t IN (SELECT nt.TemplateId FROM cfg.TemplateVersion nt WHERE nt.WorkflowMode = 1)
                            UNION ALL
                            SELECT z.d, z.j, z.t FROM @docs z
                            WHERE z.t IS NULL
                              AND z.j IN (SELECT pt.ProjectId FROM doc.ProjectTemplate pt
                                          JOIN cfg.TemplateVersion nt ON nt.TemplateId = pt.TemplateId AND nt.WorkflowMode = 1)) x
                      JOIN wf.ApprovalState a ON a.DocumentId = x.d AND a.PeriodKey >= @yearFrom AND a.PeriodKey <= @yearTo) m
                JOIN cfg.TemplateVersion nv
                  ON nv.WorkflowMode = 1
                     AND nv.Id = CASE WHEN m.t IS NULL THEN doc.fn_VersionOf(m.j, m.PeriodKey)
                                      ELSE doc.fn_TemplateVersionOf(m.j, m.t, m.PeriodKey) END;
            -- What still holds a group back (2: Approved; a version without approval holds nothing) and in which months.
            INSERT INTO @waiting (d, n)
            SELECT held.d,
                   SUM(CASE WHEN held.blocking > 0 THEN CASE WHEN held.here > 0 THEN held.total ELSE 0 END
                            WHEN held.named = 0 THEN 0
                            WHEN held.reopenedAt IS NULL THEN held.old
                            WHEN held.reopenedAt < DATEADD(SECOND, -@issueWriteWithin, @now) THEN held.total
                            ELSE 0 END)
            FROM (SELECT x.d, g.h, MAX(g.total) AS total, MAX(g.old) AS old,
                         COUNT(CASE WHEN a.Status = 2 THEN 1 END) AS blocking,
                         COUNT(CASE WHEN a.Status = 2 AND a.PeriodKey >= @issueFrom AND a.PeriodKey <= @issueTo THEN 1 END) AS here,
                         COUNT(CASE WHEN m.PeriodKey >= @issueFrom AND m.PeriodKey <= @issueTo THEN 1 END) AS named,
                         MAX(a.ReopenedAt) AS reopenedAt
                  FROM @docs x
                  CROSS APPLY ({WaitingGroups}) g
                  INNER HASH JOIN ext.WaitingBlockerMonth m ON m.BlockersHash = g.h
                  LEFT HASH JOIN (SELECT a.DocumentId, a.SheetDefId, a.PeriodKey, ISNULL(a.SheetCopyId, 0) AS copy, a.Status, a.ReopenedAt
                                  FROM @docs y
                                  INNER LOOP JOIN wf.ApprovalState a WITH (FORCESEEK, INDEX(IX_ApprovalState_Document))
                                    ON a.DocumentId = y.d AND a.PeriodKey >= @yearFrom AND a.PeriodKey <= @yearTo
                                  WHERE NOT EXISTS (SELECT 1 FROM @noApproval na WHERE na.d = a.DocumentId AND na.p = a.PeriodKey)) a
                    ON a.DocumentId = x.d AND a.SheetDefId = m.SheetDefId AND a.PeriodKey = m.PeriodKey AND a.copy = m.CopyKey
                  GROUP BY x.d, g.h) held
            GROUP BY held.d;
        END;

        -- Months whose check is older than the source or the results, with what that check counted about the source (o: NULL - not known).
        DECLARE @older TABLE (d bigint NOT NULL, p int NOT NULL, j int NOT NULL, o int NULL, n int NOT NULL, PRIMARY KEY (d, p));
        IF @issueExact = 1
            INSERT INTO @older (d, p, j, o, n)
            SELECT k.d, k.p, k.j, CAST(JSON_VALUE(q.counts, '$.IssueCounts.src.o') AS int),
                   ISNULL(CAST(JSON_VALUE(q.counts, '$.IssueCounts.src.n') AS int), 0)
            FROM @sources k
            -- At most one current run of the document and one of the whole project: two seeks, not all runs of the month for each document.
            CROSS APPLY (SELECT MAX(two.Id) AS id
                         FROM (SELECT r.Id FROM calc.CalculationRun r WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE r.ProjectId = k.j AND r.PeriodKey = k.p AND r.DocumentId = k.d
                                 AND r.CalcSubjectId IS NULL AND r.Status = N'{CalculationRun.CurrentStatus}'
                               UNION ALL
                               SELECT r.Id FROM calc.CalculationRun r WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE r.ProjectId = k.j AND r.PeriodKey = k.p AND r.DocumentId IS NULL
                                 AND r.CalcSubjectId IS NULL AND r.Status = N'{CalculationRun.CurrentStatus}') two) run
            LEFT JOIN @heads h ON h.d = k.d AND h.p = k.p
            LEFT JOIN @saved q ON q.d = k.d AND q.p = k.p
            WHERE k.st IS NOT NULL AND run.id IS NOT NULL
              AND (h.head IS NULL OR LEFT(h.head, LEN(@issueSavedStart) + 1) <> N'[' + @issueSavedStart
                   OR CHARINDEX(CONCAT(N',"st":"', k.st, N'","run":', run.id, @issueNoteEnd), LEFT(h.head, 200)) = 0);

        SELECT n.d AS DocumentId, SUM(n.errors) AS Errors, SUM(n.warnings) AS Warnings,
               CAST(CASE WHEN EXISTS (SELECT 1 FROM @older o WHERE o.d = n.d) THEN 1 ELSE 0 END AS bit) AS AtLeast,
               CAST(0 AS bit) AS HasLateRows, CAST(NULL AS int) AS OlderMonth, CAST(NULL AS int) AS OlderProject, CAST(0 AS bit) AS Known
        FROM (
            SELECT k.d, k.na + k.ms AS errors, 0 AS warnings FROM @sources k WHERE k.na + k.ms > 0
            UNION ALL
            SELECT q.d, 0, CAST(JSON_VALUE(q.counts, '$.IssueCounts.src.n') AS int)
            FROM @saved q
            WHERE JSON_VALUE(q.counts, '$.IssueCounts.src.n') > N'0'
            UNION ALL
            SELECT c.d, 0 AS errors, 0 AS warnings FROM @checks c
            UNION ALL
            SELECT k.d, SUM(k.e - k.se - CASE WHEN l.d IS NULL THEN 0 ELSE k.ie END) + MAX(k.se),   -- shared by the year: once
                   SUM(k.w - k.sw - CASE WHEN l.d IS NULL THEN 0 ELSE k.iw END) + MAX(k.sw)
            FROM @sheets k
            LEFT JOIN @locked l ON l.d = k.d AND l.p = k.p AND l.s = k.s AND l.copy = 0
            WHERE ISNULL(l.yearly, 0) = 0
              AND NOT EXISTS (SELECT 1 FROM @excluded h JOIN cfg.SheetDef s ON s.Id = k.s WHERE h.d = k.d AND h.code = s.Code AND h.copy = 0)
            GROUP BY k.d, k.s
            UNION ALL
            SELECT g.d, 0, g.n FROM @waiting g
            UNION ALL
            SELECT e.d, 1, 0 FROM @errors e WHERE e.isRoot = 1
            UNION ALL
            SELECT e.d, 0, 1 FROM @errors e WHERE e.isMark = 1
            UNION ALL
            SELECT w.d, 1, 0
            FROM (SELECT DISTINCT e.d, e.p, e.copy, e.sp, e.st, e.sr, e.sc FROM @errors e WHERE e.isRoot = 0 AND e.isMark = 0) w
            WHERE NOT EXISTS (SELECT 1 FROM @errors root
                              WHERE root.isRoot = 1 AND root.d = w.d AND root.p = w.p AND root.copy = w.copy
                                AND root.p = w.sp AND root.t = w.st AND root.r = w.sr AND root.c = w.sc)
            UNION ALL
            SELECT i.d, CASE WHEN i.kind = N'{CalculationIssue.StepErrorKind}' THEN 1 ELSE 0 END,
                   CASE WHEN i.kind = N'{CalculationIssue.StepErrorKind}' THEN 0 ELSE 1 END
            FROM @problems i
            WHERE i.kind <> N'{CalculationIssue.StepErrorKind}'
               OR NOT EXISTS (SELECT 1 FROM @errors e
                              WHERE e.isRoot = 1 AND e.d = i.d AND e.p = i.p AND e.t = i.t AND e.copy = i.copy AND e.r = i.r)
        ) n
        GROUP BY n.d
        UNION ALL
        SELECT l.d, 0, 0, CAST(0 AS bit), CAST(1 AS bit), NULL, NULL, CAST(0 AS bit) FROM @late l
        UNION ALL
        SELECT o.d, ISNULL(o.o, 0), o.n, CAST(1 AS bit), CAST(0 AS bit), o.p, o.j, CAST(CASE WHEN o.o IS NULL THEN 0 ELSE 1 END AS bit) FROM @older o;
        """;

    /// <summary>
    /// Issues of the given documents. A document that is not in the answer was never checked in these months and has no
    /// calculation problem: «not known», which is not zero.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="exclusion">Which rows a methodology leaves out; <c>null</c> - worked out over the same context.</param>
    /// <param name="sources">Notes about source documents; <c>null</c> (tests) — none.</param>
    /// <param name="documentIds">Documents of the page.</param>
    /// <param name="months">Month or year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyDictionary<long, DocumentIssueCount>> OfDocumentsAsync(
        EcrDbContext db, IRowExclusion? exclusion, DocumentSourceNotes? sources, IReadOnlyCollection<long> documentIds, IssueMonths months, CancellationToken ct)
        => documentIds.Count == 0
            ? new Dictionary<long, DocumentIssueCount>()
            : await ReadAsync(db, exclusion, sources, documentIds, projectIds: [], months, exact: true, ct).ConfigureAwait(false);

    /// <summary>
    /// Documents with at least one issue, as JSON for the summary query. Only documents of the reader's projects are counted; the finer
    /// limits (hidden sheets, a limited role) are applied by the summary query.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="exclusion">Which rows a methodology leaves out; <c>null</c> - worked out over the same context.</param>
    /// <param name="sources">Notes about source documents; <c>null</c> (tests) — none.</param>
    /// <param name="projectIds">Projects of the reader; <c>null</c> — all.</param>
    /// <param name="documentIds">Documents opened to the reader outside those projects.</param>
    /// <param name="months">Month or year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<string> WithIssuesJsonAsync(
        EcrDbContext db, IRowExclusion? exclusion, DocumentSourceNotes? sources, IReadOnlyCollection<int>? projectIds, IReadOnlyCollection<long> documentIds, IssueMonths months,
        CancellationToken ct)
        => JsonSerializer.Serialize(
            (await ReadAsync(db, exclusion, sources, documentIds, projectIds, months, exact: false, ct).ConfigureAwait(false))
                .Where(d => d.Value.Total > 0)
                .Select(d => d.Key)
                .Order());

    private static async Task<IReadOnlyDictionary<long, DocumentIssueCount>> ReadAsync(
        EcrDbContext db, IRowExclusion? exclusion, DocumentSourceNotes? sources, IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int>? projectIds, IssueMonths months,
        bool exact, CancellationToken ct)
    {
        IReadOnlyList<SourceNote> notes = sources is null
            ? []
            : await sources.OfListAsync(documentIds, projectIds, months, withState: exact, ct).ConfigureAwait(false);

        // Not composed (ToListAsync): a batch with table variables cannot be a subquery.
        var rows = await db.Database
            .SqlQueryRaw<Row>(
                Sql,
                Text("@issueDocuments", JsonSerializer.Serialize(documentIds)),
                Text("@issueProjects", projectIds is null ? null : JsonSerializer.Serialize(projectIds)),
                new SqlParameter("@issueFrom", months.From),
                new SqlParameter("@issueTo", months.To),
                Text("@issueCountsMarker", CheckIssueCounts.CountsMarker),
                Text("@issueSavedStart", CheckIssueCounts.SavedStart),
                new SqlParameter("@issueApproved", (int)DocumentStatus.Approved),
                Text("@issueNoteEnd", "}"),
                Text("@issueRowsMarker", CheckIssueCounts.RowsMarker),
                new SqlParameter("@issueExact", exact),
                new SqlParameter("@issueWriteWithin", (int)Ecr.Application.Documents.Waiting.WaitingBlockers.WriteWithin.TotalSeconds),
                Text("@issueShortLivedGates", JsonSerializer.Serialize(CheckIssueCounts.LiveGateKeys)),
                Text("@issueSources", SourceNote.Json(notes)))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var counts = rows.Where(r => !r.HasLateRows && r.OlderMonth is null)
            .ToDictionary(r => r.DocumentId, r => new DocumentIssueCount(r.Errors, r.Warnings, r.AtLeast));
        if (sources?.Recount is { } recount)
        {
            await CountAnewAsync(counts, [.. rows.Where(r => r.OlderMonth is not null)], recount, ct).ConfigureAwait(false);
        }

        var late = rows.Where(r => r.HasLateRows).Select(r => r.DocumentId).ToList();
        if (late.Count > 0)
        {
            foreach (var (document, columns) in await LateRowYearResults.CountAsync(db, exclusion, late, months.From, months.To, ct).ConfigureAwait(false))
            {
                var other = counts.GetValueOrDefault(document);
                counts[document] = new DocumentIssueCount(other.Errors, other.Warnings + columns, other.AtLeast);
            }
        }

        return counts;
    }

    /// <summary>
    /// Replaces what older checks say about the source by what is there now. A document with a month that is not counted anew keeps
    /// «at least»; the numbers of its other months are right all the same.
    /// </summary>
    /// <param name="counts">Counts of the page.</param>
    /// <param name="older">Months whose check is older than the source or the results.</param>
    /// <param name="recount">Counts anew.</param>
    /// <param name="ct">Cancellation token.</param>
    private static async Task CountAnewAsync(
        Dictionary<long, DocumentIssueCount> counts, List<Row> older, SourceNotesRecount recount, CancellationToken ct)
    {
        var asked = older.Where(r => r.Known && counts.ContainsKey(r.DocumentId)).ToList();
        if (asked.Count == 0)
        {
            return;
        }

        var found = await recount
            .OfMonthsAsync([.. asked.Select(r => new SourceNotesRecount.Month(r.DocumentId, r.OlderProject!.Value, r.OlderMonth!.Value))], ct)
            .ConfigureAwait(false);
        foreach (var document in older.Where(r => counts.ContainsKey(r.DocumentId)).GroupBy(r => r.DocumentId))
        {
            var count = counts[document.Key];
            var all = true;
            foreach (var month in document)
            {
                if (!month.Known || !found.TryGetValue((month.DocumentId, month.OlderMonth!.Value), out var now))
                {
                    all = false;
                    continue;
                }

                count = count with { Errors = count.Errors - month.Errors + now.Outdated, Warnings = count.Warnings - month.Warnings + now.Noted };
            }

            counts[document.Key] = count with { AtLeast = !all };
        }
    }

    private static SqlParameter Text(string name, string? value)
        => new(name, System.Data.SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value };

    /// <summary>
    /// Row of the query; the column names are the property names. With <paramref name="OlderMonth"/>: a month whose check is older than the
    /// source or the results; its errors and warnings are only what that check counted about the source, <paramref name="Known"/> or not.
    /// </summary>
    public sealed record Row(
        long DocumentId, int Errors, int Warnings, bool AtLeast, bool HasLateRows, int? OlderMonth, int? OlderProject, bool Known);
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
