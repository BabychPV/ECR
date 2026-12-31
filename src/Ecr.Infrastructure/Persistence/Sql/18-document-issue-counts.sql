-- src/Ecr.Infrastructure/Persistence/Sql/18-document-issue-counts.sql
-- =====================================================================
-- The number of issues of documents for the page Documents: one command for a page of the list and for the counter above it.
--
-- A procedure, because the text has 19 table variables: sent as a command, the server makes and drops them on every call (about
-- 5,700 pages read and 100 ms of processor time, also for no document at all); in a procedure it keeps them.
--
-- The ONLY text of this question. What it counts and why is written at DocumentIssueCounts.cs, which calls it. The codes in quotes and three
-- parts (approvals of the first month, results out of date, rows added after the approval) also belong to the program:
-- DocumentIssueProcedureTests is red when they differ. Change both together.
--
-- Reads only, with the rights of the caller. Can be run again at any time. An older program does not call it.
-- =====================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;   -- kept with the procedure: it reads an index with a filter
GO

CREATE OR ALTER PROCEDURE doc.usp_DocumentIssueCounts
    @issueDocuments nvarchar(max),
    @issueProjects nvarchar(max),
    @issueFrom int,
    @issueTo int,
    @issueCountsMarker nvarchar(max),
    @issueSavedStart nvarchar(max),
    @issueApproved int,
    @issueNoteEnd nvarchar(max),
    @issueRowsMarker nvarchar(max),
    @issueExact bit,
    @issueWriteWithin int,
    @issueShortLivedGates nvarchar(max),
    @issueSources nvarchar(max)
AS
BEGIN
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

    -- Nothing is asked: no statement below gets a plan made for no document, which would be kept for the next thousand.
    IF NOT EXISTS (SELECT 1 FROM @docs)
    BEGIN
        SELECT CAST(0 AS bigint) AS DocumentId, 0 AS Errors, 0 AS Warnings, CAST(0 AS bit) AS AtLeast, CAST(0 AS bit) AS HasLateRows WHERE 1 = 0;
        RETURN;
    END;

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

    -- Its counts are at the start of its text: only the start is read, once. It is kept up to the counts and 200 characters more (the run and the
    -- source stand in the first 200): with all 4,000 each check filled a page of its own, 14 pages to write it where 4 read it.
    -- Compared as bytes: looking for the marks by the rules of a language took 50 times the processor time.
    DECLARE @heads TABLE (d bigint NOT NULL, p int NOT NULL, id bigint NOT NULL, head nvarchar(4000) COLLATE Latin1_General_BIN2 NOT NULL, PRIMARY KEY (d, p));
    INSERT INTO @heads (d, p, id, head)
    SELECT c.d, c.p, c.id, LEFT(t.head, CHARINDEX(N',' + @issueRowsMarker, t.head) + 200)
    FROM @checks c
    JOIN wf.ValidationResult v ON v.Id = c.id
    CROSS APPLY (SELECT CAST(v.MessagesJson AS nvarchar(4000)) COLLATE Latin1_General_BIN2 AS head) t
    WHERE c.found > 0 OR @issueSources <> N'[]';
    -- Whether its counts are taken, and where its rows start; the counts end two characters before. The text stays in @heads alone: a second copy of
    -- 4,000 characters made SQL Server 2019 set 1,500 pages aside for it, for one document too.
    DECLARE @saved TABLE (d bigint NOT NULL, p int NOT NULL, id bigint NOT NULL, counted bit NOT NULL, rowsAt int NOT NULL, PRIMARY KEY (d, p));
    INSERT INTO @saved (d, p, id, counted, rowsAt)
    SELECT e.d, e.p, e.id,
           -- The first version also counted the gates about the source, which are read live now: where there is a source, the
           -- findings are counted instead, until the next check of the month.
           CASE WHEN f.at > 0
                 AND (LEFT(e.head, LEN(@issueSavedStart) + 1) = N'[' + @issueSavedStart
                      OR NOT EXISTS (SELECT 1 FROM @sources k WHERE k.d = e.d AND k.p = e.p))
                THEN 1 ELSE 0 END,
           f.at + 1
    FROM @heads e
    CROSS APPLY (SELECT CASE WHEN LEFT(e.head, LEN(@issueCountsMarker) + 1) = N'[' + @issueCountsMarker
                             THEN CHARINDEX(N',' + @issueRowsMarker, e.head) ELSE 0 END AS at) f;

    DECLARE @sheets TABLE (d bigint NOT NULL, p int NOT NULL, s int NOT NULL, e int NOT NULL, w int NOT NULL, ie int NOT NULL, iw int NOT NULL,
                           se int NOT NULL, sw int NOT NULL,   -- of them numbers shared by the year
                           PRIMARY KEY (d, p, s));
    INSERT INTO @sheets (d, p, s, e, w, ie, iw, se, sw)
    SELECT q.d, q.p, m.s, m.e, m.w, m.ie, m.iw, ISNULL(m.se, 0), ISNULL(m.sw, 0)
    FROM @saved q
    JOIN @heads h ON h.d = q.d AND h.p = q.p
    CROSS APPLY OPENJSON(CASE WHEN q.counted = 1 THEN SUBSTRING(h.head, 2, q.rowsAt - 3) END, '$.IssueCounts.sheets') WITH (s int, e int, w int, ie int, iw int, se int, sw int) m
    WHERE q.counted = 1;

    -- A check without the counts: from its findings.
    DECLARE @findings TABLE (
        d bigint NOT NULL, p int NOT NULL, t int NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NULL,
        isError int NOT NULL, isInput int NOT NULL, isEmpty int NOT NULL, isShared int NOT NULL,
        n int NOT NULL,   -- how many issues the finding stands for
        INDEX ix CLUSTERED (d, p, t, r));   -- a kept plan may be one made for no document: each look-up has to be a seek
    IF EXISTS (SELECT 1 FROM @saved s JOIN @checks c ON c.d = s.d AND c.p = s.p WHERE s.counted = 0 AND c.found > 0)
    BEGIN
        INSERT INTO @findings (d, p, t, r, isError, isInput, isEmpty, isShared, n)
        SELECT q.d, q.p, m.TableDefId, m.RowKey, CASE WHEN m.Severity = 2 THEN 1 ELSE 0 END,
               CASE WHEN m.RuleCode = N'ECR-CALC-0437' THEN 1 ELSE 0 END,
               CASE WHEN m.RowKey IS NOT NULL
                     AND m.RuleCode IN (N'ECR-CELL-0422', N'ECR-CALC-0437')
                    THEN 1 ELSE 0 END,
               CASE WHEN m.Shared IS NULL THEN 0 ELSE 1 END,
               CASE WHEN m.MessageKey = N'validation.unit.more' AND TRY_CAST(m.More AS int) > 0 THEN TRY_CAST(m.More AS int) ELSE 1 END
        FROM @saved q
        JOIN wf.ValidationResult v ON v.Id = q.id
        CROSS APPLY OPENJSON(v.MessagesJson) WITH (
            Severity int '$.Severity', RuleCode nvarchar(max) '$.RuleCode', TableDefId int '$.TableDefId',
            RowKey nvarchar(100) '$.RowKey', MessageKey nvarchar(400) '$.MessageKey',
            Shared nvarchar(20) '$.Params.sharedByYear', More nvarchar(20) '$.Params.count') m
        WHERE q.counted = 0
          AND m.TableDefId IS NOT NULL
          AND m.RuleCode NOT IN (N'FORMULA-ERROR', N'ISSUES-OUTDATED')
          AND (m.MessageKey IS NULL
               OR m.MessageKey NOT IN (SELECT g.value COLLATE DATABASE_DEFAULT FROM OPENJSON(@issueShortLivedGates) g));

        INSERT INTO @sheets (d, p, s, e, w, ie, iw, se, sw)
        SELECT f.d, f.p, ISNULL(t.SheetDefId, 0), SUM(f.isError * f.n), SUM((1 - f.isError) * f.n),
               SUM(f.isInput * f.isError), SUM(f.isInput * (1 - f.isError)), SUM(f.isShared * f.isError), SUM(f.isShared * (1 - f.isError))
        FROM @findings f
        JOIN @saved q ON q.d = f.d AND q.p = f.p
        LEFT JOIN cfg.TableDef t ON t.Id = f.t
        GROUP BY f.d, f.p, ISNULL(t.SheetDefId, 0);
    END;

    -- Sheets that are excluded from their document (copy 0: the original); usually none. Looked up by document (F352): the plan is kept, and one made for a
    -- thousand documents read the sheets of all for a single one.
    DECLARE @excluded TABLE (d bigint NOT NULL, code nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, copy bigint NOT NULL, PRIMARY KEY (d, code, copy));
    INSERT INTO @excluded (d, code, copy)
    SELECT DISTINCT h.DocumentId, hs.Code, CASE WHEN h.CopyOfId IS NULL THEN 0 ELSE h.Id END
    FROM @docs x
    JOIN doc.DocumentSheet h WITH (FORCESEEK) ON h.DocumentId = x.d AND h.IsIncluded = 0
    JOIN cfg.SheetDef hs ON hs.Id = h.SheetDefId;

    DECLARE @problems TABLE (
        d bigint NOT NULL, p int NOT NULL, t int NOT NULL, copy bigint NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
        kind nvarchar(32) COLLATE DATABASE_DEFAULT NOT NULL, s int NOT NULL, PRIMARY KEY (d, p, t, copy, r, kind));
    INSERT INTO @problems (d, p, t, copy, r, kind, s)
    SELECT DISTINCT q.DocumentId, q.PeriodKey, q.TableDefId, ISNULL(q.SheetCopyId, 0),
           -- held: one per column; a wrong gas composition: one for each
           CASE WHEN q.Kind IN (N'YearResultHeld', N'CompositionSum') THEN q.StepCode ELSE q.RowKey END,
           CASE WHEN q.Kind IN (N'StepError', N'MissingInputs',
                                N'CategoryRuleRejected', N'YearResultHeld',
                                N'CompositionSum')
                THEN q.Kind ELSE N'NoMatchingRule' END, s.Id
    FROM @docs x
    JOIN calc.CalculationIssue q ON q.DocumentId = x.d AND q.PeriodKey >= @issueFrom AND q.PeriodKey <= @issueTo
    JOIN cfg.TableDef t ON t.Id = q.TableDefId
    JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
    WHERE q.Kind NOT IN (N'RowInactive', N'RegistryNote')
      AND NOT EXISTS (SELECT 1 FROM @excluded h WHERE h.d = q.DocumentId AND h.code = s.Code AND h.copy = ISNULL(q.SheetCopyId, 0));

    -- A wrong gas composition is one of a month, whatever the number of its tables and copies that read it.
    DELETE o FROM @problems o
    WHERE o.kind = N'CompositionSum'
      AND EXISTS (SELECT 1 FROM @problems y
                  WHERE y.d = o.d AND y.p = o.p AND y.kind = o.kind AND y.r = o.r AND (y.t < o.t OR (y.t = o.t AND y.copy < o.copy)));

    -- Sheets whose first month of the year is approved: what is worked out there stays as it is.
    DECLARE @lateFrom int = @issueFrom, @lateTo int = @issueTo, @calculated tinyint = 8;
    DECLARE @approved TABLE (Id bigint NOT NULL, DocumentId bigint NOT NULL, SheetDefId int NOT NULL, PeriodKey int NOT NULL, j int NOT NULL, ApprovedRowMark bigint NULL,
                             ApprovedAt datetime2(3) NULL, SheetCopyId bigint NULL, PRIMARY KEY (DocumentId, PeriodKey, SheetDefId));   -- copy: NULL, asked by ApprovedNumbersMoment
    INSERT INTO @approved (Id, DocumentId, SheetDefId, PeriodKey, j, ApprovedRowMark, ApprovedAt, SheetCopyId)
    SELECT a.Id, a.DocumentId, a.SheetDefId, a.PeriodKey, x.j, a.ApprovedRowMark, a.ApprovedAt, a.SheetCopyId
    FROM @docs x
    INNER LOOP JOIN wf.ApprovalState a WITH (FORCESEEK, INDEX(IX_ApprovalState_Document))
      ON a.DocumentId = x.d AND a.PeriodKey >= @lateFrom AND a.PeriodKey <= @lateTo AND a.SheetCopyId IS NULL AND a.Status = 2   -- 2: Approved
    INNER LOOP JOIN cfg.SheetDef s ON s.Id = a.SheetDefId
    INNER LOOP JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId AND v.Layout = 1 AND v.WorkflowMode <> 1   -- 1: YearWithMonthColumns, 1: None
         AND NOT EXISTS (SELECT 1 FROM doc.Period p WHERE p.ProjectId = x.j AND p.PeriodKey > a.PeriodKey / 100 * 100 AND p.PeriodKey < a.PeriodKey);

    -- Results of the year kept there although their inputs changed since: one per column.
    INSERT INTO @problems (d, p, t, copy, r, kind, s)
    SELECT DISTINCT a.DocumentId, a.PeriodKey, t.Id, 0, c.Code, N'YearResultOutdated', a.SheetDefId
    FROM @approved a
    CROSS APPLY (SELECT a.j) x
    CROSS APPLY (SELECT TOP (1) r.StartedAt, ISNULL(r.InputsAsOfUtc, r.StartedAt) AS inputs
                 FROM calc.CalculationRun r
                 WHERE r.ProjectId = x.j AND r.PeriodKey = a.PeriodKey AND r.Status = N'Current'
                   AND (r.DocumentId = a.DocumentId OR r.DocumentId IS NULL)
                 ORDER BY CASE WHEN r.DocumentId IS NULL THEN 1 ELSE 0 END, r.Id DESC) run   -- a run of the document before one of the project
    CROSS APPLY (SELECT MIN(rc.ChangedAt) AS since
                 FROM aud.RowChange rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                 WHERE rc.DocumentId = a.DocumentId AND rc.PeriodKey = a.PeriodKey AND rc.ChangedAt > run.inputs AND rc.Origin = N'ReadByOtherMonth'
                   AND (rc.ChangedAt > run.StartedAt OR rc.ChangedAt > a.ApprovedAt
                        OR rc.ChangedAt > (SELECT TOP (1) CASE WHEN k.facts IS NOT NULL
                         THEN ISNULL(TRY_CONVERT(datetime2(3), JSON_VALUE(k.facts, '$.c'), 127),
                                     (SELECT d.CreatedAt FROM doc.Document AS d WHERE d.Id = a.DocumentId)) END
       FROM wf.ApprovalEvent e
       CROSS APPLY (SELECT CASE WHEN e.Reason LIKE N'outOfDate=%' THEN SUBSTRING(e.Reason, LEN(N'outOfDate=') + 1, 4000) END AS txt) q
       CROSS APPLY (SELECT CASE WHEN ISJSON(q.txt) = 1 THEN q.txt END AS facts) k
      WHERE e.DocumentId = a.DocumentId AND e.PeriodKey = a.PeriodKey AND e.SheetDefId = a.SheetDefId
        AND (e.SheetCopyId = a.SheetCopyId OR (e.SheetCopyId IS NULL AND a.SheetCopyId IS NULL))
        AND e.Action = 2 AND e.At = a.ApprovedAt   -- one moment for both: only this event is read
      ORDER BY e.Id DESC))
                   AND EXISTS (SELECT 1 FROM cfg.TableDef mt WHERE mt.Id = rc.TableDefId AND mt.SheetDefId = a.SheetDefId)) mark
    INNER LOOP JOIN cfg.TableDef t ON t.SheetDefId = a.SheetDefId AND t.IsDeleted = 0
    INNER LOOP JOIN cfg.CalculationBinding b ON b.TableDefId = t.Id AND b.IsActive = 1
    INNER LOOP JOIN cfg.ColumnDef c ON c.Id = b.ColumnDefId AND c.DataType = @calculated AND c.IsMonthColumn = 0 AND c.IsDeleted = 0
    INNER LOOP JOIN doc.TableInstance i ON i.PeriodKey = a.PeriodKey AND i.DocumentId = a.DocumentId AND i.TableDefId = t.Id AND i.SheetCopyId IS NULL
    CROSS APPLY (SELECT MIN(r.RowKey) AS firstRow, COUNT(*) AS n
                 FROM doc.TableRow r
                 WHERE r.PeriodKey = a.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
                   AND (r.RowDefId IS NOT NULL OR a.ApprovedRowMark IS NULL OR r.Id <= a.ApprovedRowMark)) shown
    WHERE mark.since IS NOT NULL AND shown.n > 0
      -- A column added after the approval has no number that could be out of date: LateRowYearResults names it.
      AND NOT EXISTS (SELECT 1 FROM wf.ApprovedLateColumn m WHERE m.ApprovalStateId = a.Id AND m.ColumnDefId = c.Id)
      -- Changed was not only a row of this table that was added after the approval: that one is named by LateRowYearResults.
      AND (EXISTS (SELECT 1 FROM doc.Period p
                   JOIN aud.RowChange gone WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                     ON gone.DocumentId = a.DocumentId AND gone.PeriodKey = p.PeriodKey AND gone.ChangedAt > run.inputs AND gone.Action = 2   -- 2: Deleted
                   WHERE p.ProjectId = x.j AND p.PeriodKey > a.PeriodKey AND p.PeriodKey < (a.PeriodKey / 100 + 1) * 100)
           OR EXISTS (SELECT 1 FROM doc.Period p
                      JOIN aud.CellChange e WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                        ON e.DocumentId = a.DocumentId AND e.PeriodKey = p.PeriodKey AND e.ChangedAt > run.inputs
                      LEFT JOIN doc.TableRow er ON er.PeriodKey = e.PeriodKey AND er.Id = e.TableRowId
                      -- A value put back is no change: the first old value since then against the value of today, numbers as numbers.
                      CROSS APPLY (SELECT TOP (1) f.OldValue
                                   FROM aud.CellChange f WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                   WHERE f.DocumentId = e.DocumentId AND f.TableRowId = e.TableRowId AND f.ColumnDefId = e.ColumnDefId
                                     AND f.PeriodKey = e.PeriodKey AND f.ChangedAt > run.inputs
                                   ORDER BY f.ChangedAt, f.Id) was
                      CROSS APPLY (SELECT TOP (1) l.NewValue
                                   FROM aud.CellChange l WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                   WHERE l.DocumentId = e.DocumentId AND l.TableRowId = e.TableRowId AND l.ColumnDefId = e.ColumnDefId
                                     AND l.PeriodKey = e.PeriodKey AND l.ChangedAt > run.inputs
                                   ORDER BY l.ChangedAt DESC, l.Id DESC) today
                      WHERE p.ProjectId = x.j AND p.PeriodKey > a.PeriodKey AND p.PeriodKey < (a.PeriodKey / 100 + 1) * 100
                        AND ISNULL(was.OldValue, N'') <> ISNULL(today.NewValue, N'')
                        AND NOT (TRY_CONVERT(decimal(38, 12), was.OldValue) IS NOT NULL AND TRY_CONVERT(decimal(38, 12), today.NewValue) IS NOT NULL
                                 AND TRY_CONVERT(decimal(38, 12), was.OldValue) = TRY_CONVERT(decimal(38, 12), today.NewValue)
                                 AND EXISTS (SELECT 1 FROM cfg.ColumnDef ec WHERE ec.Id = e.ColumnDefId AND ec.DataType <> 0))   -- 0: String
                        AND NOT EXISTS (SELECT 1 FROM doc.TableInstance ei
                                        JOIN doc.TableRow late ON late.PeriodKey = a.PeriodKey AND late.TableInstanceId = i.Id AND late.RowKey = er.RowKey
                                             AND late.IsDeleted = 0 AND late.RowDefId IS NULL AND late.Id > a.ApprovedRowMark
                                        WHERE ei.PeriodKey = er.PeriodKey AND ei.Id = er.TableInstanceId AND ei.TableDefId = t.Id)))
      AND NOT EXISTS (SELECT 1 FROM calc.CalculationIssue h
                      WHERE h.DocumentId = a.DocumentId AND h.PeriodKey = a.PeriodKey AND h.TableDefId = t.Id AND h.SheetCopyId IS NULL
                        AND h.Kind = N'YearResultHeld' AND h.StepCode = c.Code)
      AND NOT EXISTS (SELECT 1 FROM @excluded h WHERE h.d = a.DocumentId AND h.copy = 0
                            AND h.code = (SELECT s.Code FROM cfg.SheetDef s WHERE s.Id = a.SheetDefId));

    -- Documents with rows or columns added after that approval: the columns without a result are counted by LateRowYearResults.
    DECLARE @late TABLE (d bigint NOT NULL PRIMARY KEY);
    INSERT INTO @late (d)
    SELECT DISTINCT a.DocumentId
    FROM @approved a
    INNER LOOP JOIN cfg.TableDef t ON t.SheetDefId = a.SheetDefId AND t.IsDeleted = 0
    INNER LOOP JOIN doc.TableInstance i ON i.PeriodKey = a.PeriodKey AND i.DocumentId = a.DocumentId AND i.TableDefId = t.Id AND i.SheetCopyId IS NULL
    WHERE EXISTS (SELECT 1 FROM wf.ApprovedLateColumn m JOIN cfg.ColumnDef c ON c.Id = m.ColumnDefId
                  WHERE m.ApprovalStateId = a.Id AND c.TableDefId = t.Id)
       OR (a.ApprovedRowMark IS NOT NULL
           AND EXISTS (SELECT 1 FROM doc.TableRow r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                       WHERE r.PeriodKey = a.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0 AND r.RowDefId IS NULL
                         AND r.Id > a.ApprovedRowMark));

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
    WHERE o.kind = N'MissingInputs'
      AND EXISTS (SELECT 1 FROM @locked l WHERE l.d = o.d AND l.p = o.p AND l.s = o.s AND l.copy = o.copy);

    -- A problem of a row with an empty required cell is counted as that cell. The row is looked up in the text of the rows
    -- ("i":1 - only inputs of methodologies are empty in it); parsing all the rows costs far more than looking a few up.
    -- Whether a document has any issue at all (@issueExact = 0) does not depend on this: that cell is an issue itself.
    DECLARE @rows TABLE (d bigint NOT NULL, p int NOT NULL, txt nvarchar(max) COLLATE Latin1_General_BIN2 NOT NULL, PRIMARY KEY (d, p));
    IF @issueExact = 1
    BEGIN
        INSERT INTO @rows (d, p, txt)
        SELECT q.d, q.p, SUBSTRING(v.MessagesJson COLLATE Latin1_General_BIN2, q.rowsAt, n.length)
        FROM @saved q
        JOIN @heads h ON h.d = q.d AND h.p = q.p
        CROSS APPLY (SELECT CAST(JSON_VALUE(CASE WHEN q.counted = 1 THEN SUBSTRING(h.head, 2, q.rowsAt - 3) END, '$.IssueCounts.rows') AS int) AS length) n
        JOIN wf.ValidationResult v ON v.Id = q.id
        WHERE q.counted = 1 AND n.length > LEN(@issueRowsMarker) + 3
          AND EXISTS (SELECT 1 FROM @problems y
                      WHERE y.d = q.d AND y.p = q.p AND y.copy = 0 AND y.kind NOT IN (N'StepError', N'CompositionSum', N'YearResultHeld', N'YearResultMissing', N'YearResultOutdated'));
        DELETE o FROM @problems o
        JOIN @rows q ON q.d = o.d AND q.p = o.p
        CROSS APPLY (SELECT CONCAT(N'"t":', o.t, N',"r":"', REPLACE(STRING_ESCAPE(o.r, 'json'), N'\/', N'/'), N'","i":')
                            COLLATE Latin1_General_BIN2 AS txt) k
        CROSS APPLY (SELECT CHARINDEX(k.txt, q.txt) AS at) f
        WHERE o.copy = 0 AND o.kind NOT IN (N'StepError', N'CompositionSum', N'YearResultHeld', N'YearResultMissing', N'YearResultOutdated') AND f.at > 0
          AND NOT EXISTS (SELECT 1 FROM @locked l
                          WHERE l.d = o.d AND l.p = o.p AND l.s = o.s AND l.copy = 0
                            AND (l.yearly = 1 OR SUBSTRING(q.txt, f.at + LEN(k.txt), 1) = N'1'));
        IF EXISTS (SELECT 1 FROM @findings)
            DELETE o FROM @problems o
            JOIN @findings n ON n.isEmpty = 1 AND n.d = o.d AND n.p = o.p AND n.t = o.t AND n.r = o.r
            WHERE o.copy = 0 AND o.kind NOT IN (N'StepError', N'CompositionSum', N'YearResultHeld', N'YearResultMissing', N'YearResultOutdated')
              AND NOT EXISTS (SELECT 1 FROM @locked l
                              WHERE l.d = o.d AND l.p = o.p AND l.s = o.s AND l.copy = 0 AND (l.yearly = 1 OR n.isInput = 1));
    END;

    DECLARE @errors TABLE (
        d bigint NOT NULL, p int NOT NULL, copy bigint NOT NULL, t int NOT NULL, r nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
        c int NOT NULL, isRoot bit NOT NULL, isMark bit NOT NULL,
        sp int NULL, st int NULL, sr nvarchar(100) COLLATE DATABASE_DEFAULT NULL, sc int NULL, INDEX ix (d, p, t, r));
    INSERT INTO @errors (d, p, copy, t, r, c, isRoot, isMark, sp, st, sr, sc)
    SELECT e.DocumentId, e.PeriodKey, ISNULL(e.SheetCopyId, 0), e.TableDefId, e.RowKey, e.ColumnDefId,
           CASE WHEN e.Kind = N'Error' THEN 1 ELSE 0 END,
           CASE WHEN e.ErrorCode IN (N'#APPROVED', N'#NOTCALCULATED', N'#YEARAPPROVED') THEN 1 ELSE 0 END,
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
        -- g: waiting values nobody has decided about, by blockers: total and those not seen for long (old). Read from the index of the undecided
        -- alone, in the order of the grouping; a value a person has left is not in it.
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
              CROSS APPLY (SELECT w.BlockersHash AS h, COUNT(*) AS total,
           SUM(CASE WHEN w.LastSeenAt < DATEADD(SECOND, -@issueWriteWithin, @now) THEN 1 ELSE 0 END) AS old
    FROM ext.WaitingCellValue w WITH (FORCESEEK, INDEX(IX_WaitingCellValue_Undecided))
    WHERE w.DocumentId = x.d AND w.LeftAt IS NULL AND w.PeriodKey >= @yearFrom AND w.PeriodKey <= @yearTo
      AND CASE WHEN NOT EXISTS (SELECT 1 FROM @excludedTables h WHERE h.d = w.DocumentId AND h.t = w.TableDefId) THEN 1
               -- Only here is the copy of the instance asked for.
               WHEN EXISTS (SELECT 1 FROM doc.TableInstance i
                            JOIN @excludedTables h ON h.d = w.DocumentId AND h.t = w.TableDefId AND h.copy = ISNULL(i.SheetCopyId, 0)
                            WHERE i.PeriodKey = w.PeriodKey AND i.Id = w.TableInstanceId) THEN 0
               ELSE 1 END = 1
    GROUP BY w.BlockersHash) g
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

    -- Documents with a month whose check is older than the source or the results.
    DECLARE @older TABLE (d bigint NOT NULL PRIMARY KEY);
    IF @issueExact = 1
        INSERT INTO @older (d)
        SELECT DISTINCT k.d
        FROM @sources k
        -- At most one current run of the document and one of the whole project: two seeks, not all runs of the month for each document.
        CROSS APPLY (SELECT MAX(two.Id) AS id
                     FROM (SELECT r.Id FROM calc.CalculationRun r WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                           WHERE r.ProjectId = k.j AND r.PeriodKey = k.p AND r.DocumentId = k.d
                             AND r.CalcSubjectId IS NULL AND r.Status = N'Current'
                           UNION ALL
                           SELECT r.Id FROM calc.CalculationRun r WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                           WHERE r.ProjectId = k.j AND r.PeriodKey = k.p AND r.DocumentId IS NULL
                             AND r.CalcSubjectId IS NULL AND r.Status = N'Current') two) run
        LEFT JOIN @heads h ON h.d = k.d AND h.p = k.p
        WHERE k.st IS NOT NULL AND run.id IS NOT NULL
          AND (h.head IS NULL OR LEFT(h.head, LEN(@issueSavedStart) + 1) <> N'[' + @issueSavedStart
               OR CHARINDEX(CONCAT(N',"st":"', k.st, N'","run":', run.id, @issueNoteEnd) COLLATE Latin1_General_BIN2, LEFT(h.head, 200)) = 0);

    -- A number shared by the year is judged by the check of every month: the last one decides, with nothing found too. A submitted sheet is out, and so is
    -- a month without tables of the sheet: its check has judged nothing. Of checks at one time: the most such numbers, then the later month.
    -- The same rule as in GetValidationResultHandler.SharedOnceAsync. The sheets are compared by code: the months may have two versions.
    IF EXISTS (SELECT 1 FROM @sheets WHERE se + sw > 0)
    BEGIN
        DECLARE @deciding TABLE (d bigint NOT NULL, code nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, p int NULL, PRIMARY KEY (d, code));
        INSERT INTO @deciding (d, code, p)
        SELECT x.d, x.Code, decides.p
        FROM (SELECT DISTINCT k.d, s.Code FROM @sheets k JOIN cfg.SheetDef s ON s.Id = k.s WHERE k.se + k.sw > 0) x
        OUTER APPLY (SELECT TOP (1) c.p
                     FROM @checks c
                     JOIN wf.ValidationResult v ON v.Id = c.id   -- the time is read here only: kept in the tables above it cost each question 100 pages more
                     OUTER APPLY (SELECT SUM(k.se + k.sw) AS n FROM @sheets k JOIN cfg.SheetDef s ON s.Id = k.s
                                  WHERE k.d = c.d AND k.p = c.p AND s.Code = x.Code) has
                     WHERE c.d = x.d
                       AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState a
                                       JOIN cfg.SheetDef s ON s.Id = a.SheetDefId
                                       JOIN cfg.TemplateVersion tv ON tv.Id = s.TemplateVersionId AND tv.Layout = 1   -- as in @locked
                                       WHERE a.DocumentId = c.d AND a.PeriodKey = c.p AND a.SheetCopyId IS NULL AND a.Status IN (1, 2) AND s.Code = x.Code)
                       AND (has.n > 0
                            OR EXISTS (SELECT 1 FROM doc.TableInstance i
                                       JOIN cfg.TableDef t ON t.Id = i.TableDefId
                                       JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
                                       WHERE i.PeriodKey = c.p AND i.DocumentId = c.d AND i.SheetCopyId IS NULL AND s.Code = x.Code))
                     ORDER BY v.RunAt DESC, has.n DESC, c.p DESC) decides;
        UPDATE k SET e = k.e - k.se, w = k.w - k.sw
        FROM @sheets k
        JOIN cfg.SheetDef s ON s.Id = k.s
        JOIN @deciding x ON x.d = k.d AND x.code = s.Code
        WHERE k.se + k.sw > 0 AND k.p <> ISNULL(x.p, 0);
    END;

    SELECT n.d AS DocumentId, SUM(n.errors) AS Errors, SUM(n.warnings) AS Warnings,
           CAST(CASE WHEN EXISTS (SELECT 1 FROM @older o WHERE o.d = n.d) THEN 1 ELSE 0 END AS bit) AS AtLeast,
           CAST(0 AS bit) AS HasLateRows
    FROM (
        SELECT k.d, k.na + k.ms AS errors, 0 AS warnings FROM @sources k WHERE k.na + k.ms > 0
        UNION ALL
        SELECT q.d, 0, CAST(n.waiting AS int)
        FROM @saved q
        JOIN @heads h ON h.d = q.d AND h.p = q.p
        CROSS APPLY (SELECT JSON_VALUE(CASE WHEN q.counted = 1 THEN SUBSTRING(h.head, 2, q.rowsAt - 3) END, '$.IssueCounts.src.n') AS waiting) n
        WHERE n.waiting > N'0'
        UNION ALL
        SELECT c.d, 0 AS errors, 0 AS warnings FROM @checks c
        UNION ALL
        SELECT k.d, SUM(k.e - CASE WHEN l.d IS NULL THEN 0 ELSE k.ie END), SUM(k.w - CASE WHEN l.d IS NULL THEN 0 ELSE k.iw END)
        FROM @sheets k
        LEFT JOIN @locked l ON l.d = k.d AND l.p = k.p AND l.s = k.s AND l.copy = 0
        WHERE ISNULL(l.yearly, 0) = 0
          AND NOT EXISTS (SELECT 1 FROM @excluded h JOIN cfg.SheetDef s ON s.Id = k.s WHERE h.d = k.d AND h.code = s.Code AND h.copy = 0)
        GROUP BY k.d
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
        SELECT i.d, CASE WHEN i.kind = N'StepError' THEN 1 ELSE 0 END,
               CASE WHEN i.kind = N'StepError' THEN 0 ELSE 1 END
        FROM @problems i
        WHERE i.kind <> N'StepError'
           OR NOT EXISTS (SELECT 1 FROM @errors e
                          WHERE e.isRoot = 1 AND e.d = i.d AND e.p = i.p AND e.t = i.t AND e.copy = i.copy AND e.r = i.r)
    ) n
    GROUP BY n.d
    UNION ALL
    SELECT l.d, 0, 0, CAST(0 AS bit), CAST(1 AS bit) FROM @late l;
END;
GO
