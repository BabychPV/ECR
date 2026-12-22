-- Read only: how close each generated rpt view is to the 250-table limit, now and after R4 PR 2 (frozen binding sets).
-- The formula is copied from rpt.usp_GenerateTemplateViews (05-rpt-views.sql, origin/main cc5ad51da), lines in brackets.
-- Run on a COPY. Result 1 and 2 read only cfg/arc metadata: seconds. Result 3 reads the text of every view: set @countText = 0 to skip.
-- The output holds template codes: do not paste it into a public place.
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SET LOCK_TIMEOUT 5000;

DECLARE @MonthRouting bit = 0;   -- setting Collection:MonthColumnRouting of the installation (appsettings.json: false)
DECLARE @addRv  int = 1;         -- proposed: + set items; the approval record "a" is joined before the results, so it is not counted twice
DECLARE @addOrv int = 2;         -- + set items + the approval record of the owner month
DECLARE @addRow int = 0;         -- PR 3: the late-row rule uses r.Id and "a", both already joined. 1 = safety check
DECLARE @countText bit = 1;
-- Worst case (own state lookup everywhere): @addRv = 2, @addOrv = 2, @addRow = 1.

IF OBJECT_ID('tempdb..#w') IS NOT NULL DROP TABLE #w;

WITH t AS (
    SELECT td.Id AS TableDefId, tpl.Code AS TemplateCode, tv.[Version] AS VersionText, sd.Code AS SheetCode, td.Code AS TableCode,
           td.LayoutKind,
           CASE WHEN @MonthRouting = 1 OR tv.Layout = 1 THEN 1 ELSE 0 END AS mr,                               -- [841]
           CASE WHEN tv.Layout = 1 THEN 1 ELSE 0 END AS rc,                                                    -- [845]
           CASE WHEN EXISTS (SELECT 1 FROM cfg.CalculationBinding AS b
                              WHERE b.IsActive = 1 AND b.TableDefId = td.Id AND REPLACE(b.MatchJson, CHAR(32), N'') <> N'{}')
                  OR EXISTS (SELECT 1 FROM arc.CalcSnapshotBinding AS sb
                              WHERE sb.IsActive = 1 AND sb.TableDefId = td.Id AND REPLACE(sb.MatchJson, CHAR(32), N'') <> N'{}'
                                AND EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS sm WHERE sm.PeriodKey = sb.PeriodKey))
                THEN 1 ELSE 0 END AS pred                                                                      -- [852]
      FROM cfg.TableDef AS td
      JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId AND sd.IsDeleted = 0
      JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.Status IN (1, 2)
      JOIN cfg.Template AS tpl ON tpl.Id = tv.TemplateId
     WHERE td.IsDeleted = 0),
c AS (
    SELECT t.TableDefId, cd.DataType, cd.IsMonthColumn, t.rc,
           CASE WHEN t.mr = 1 AND t.LayoutKind = 0 AND (cd.DataType NOT IN (6, 8) OR t.rc = 1)
                 AND (cd.IsMonthColumn = 0 OR cd.MonthNumber BETWEEN 1 AND 12) THEN 1 ELSE 0 END AS Routed      -- [898]
      FROM t JOIN cfg.ColumnDef AS cd ON cd.TableDefId = t.TableDefId AND cd.IsDeleted = 0),
k AS (
    SELECT TableDefId, COUNT(*) AS n,
           MAX(Routed) AS slots,                                                                               -- [1012]
           MAX(CASE WHEN Routed = 1 AND DataType NOT IN (6, 8) THEN 1 ELSE 0 END) AS sc,                       -- [1067]
           MAX(CASE WHEN DataType = 8 THEN 1 ELSE 0 END) AS calc,                                              -- @rvIds
           MAX(CASE WHEN DataType = 8 AND Routed = 1 AND rc = 1 THEN 1 ELSE 0 END) AS calcOwner                -- @orvPack
      FROM c GROUP BY TableDefId),
b AS (  -- tables of the branch before the results: one read of the cells, slot map, owner months (6 + 1), own values (2) [1023-1069]
    SELECT t.*, k.n, k.calc, k.calcOwner, 1 + k.slots + 7 * k.slots + 2 * k.slots * k.sc AS base
      FROM t JOIN k ON k.TableDefId = t.TableDefId),
s AS (SELECT 0 AS isAfter, 0 AS dRv, 0 AS dOrv, 0 AS dRow UNION ALL SELECT 1, @addRv, @addOrv, @addRow),
x AS (
    SELECT b.*, s.isAfter, s.dRv, s.dOrv, s.dRow,
           CASE WHEN b.calc = 1 AND b.pred = 0 AND b.base + s.dRow + 7 + s.dRv <= 250 THEN 1 ELSE 0 END AS rvSet,        -- [1162]
           CASE WHEN b.calc = 1 AND b.pred = 1 AND b.base + s.dRow + 8 + s.dRv <= 250 THEN 1 ELSE 0 END AS rvRow,        -- [1209]
           CASE WHEN b.calcOwner = 1 AND b.pred = 0 AND b.base + s.dRow + 7 + s.dRv + 9 + s.dOrv <= 250 THEN 1 ELSE 0 END AS orvOn   -- [1116]
      FROM b CROSS JOIN s),
h AS (
    SELECT x.*, x.base + x.dRow + x.rvSet * (7 + x.dRv) + x.rvRow * (8 + x.dRv) + x.orvOn * (9 + x.dOrv) AS hot FROM x),
r AS (
    SELECT h.*,
           -- width contract of a table without month routing: one table PER COLUMN is counted, though one read serves all [1266]
           CASE WHEN h.mr = 0 THEN h.hot + h.n - 1 ELSE h.hot END AS contractCnt,
           -- both branches; the archive branch inherits the hot count (the generator does), + 10 + 12 + 12 [1349]
           h.hot + h.hot + 10 + 12 * (h.rvSet + h.rvRow) + 12 * h.orvOn AS bothCnt
      FROM h),
f AS (
    SELECT r.*, CASE WHEN r.contractCnt > 250 OR r.bothCnt > 250 THEN 'NOT GENERATED'
                     WHEN r.calc = 0 THEN 'no results'
                     WHEN r.rvRow = 1 THEN 'per row (binding with a condition)'
                     WHEN r.rvSet = 1 AND r.orvOn = 1 THEN 'set based + owner months'
                     WHEN r.rvSet = 1 AND r.calcOwner = 1 THEN 'set based, owner months DROPPED'
                     WHEN r.rvSet = 1 THEN 'set based'
                     ELSE 'results DROPPED' END AS Branch
      FROM r)
SELECT CONCAT('v_', n.TemplateCode, '_', n.SheetCode, '_', n.TableCode, '_v', REPLACE(n.VersionText, '.', '_')) AS ViewName,
       n.TableDefId, n.n AS ColumnsCnt, n.LayoutKind, n.mr AS MonthRouting,
       n.contractCnt AS WidthNow, a.contractCnt AS WidthAfter, n.bothCnt AS TablesNow, a.bothCnt AS TablesAfter, 250 AS Limit,
       n.Branch AS BranchNow, a.Branch AS BranchAfter,
       CASE WHEN n.Branch <> a.Branch THEN 1 ELSE 0 END AS Changes
  INTO #w
  FROM f AS n JOIN f AS a ON a.TableDefId = n.TableDefId AND a.isAfter = 1
 WHERE n.isAfter = 0;

-- 1. Summary. Expected: Changes = 0 in every line.
SELECT BranchNow, BranchAfter, COUNT(*) AS Views, MAX(ColumnsCnt) AS MaxColumns, MAX(WidthNow) AS MaxWidthNow, MAX(WidthAfter) AS MaxWidthAfter,
       MAX(TablesNow) AS MaxTablesNow, MAX(TablesAfter) AS MaxTablesAfter, SUM(Changes) AS Changes
  FROM #w GROUP BY BranchNow, BranchAfter ORDER BY Changes DESC, Views DESC;

-- 2. Every view, the changed and the widest first.
SELECT * FROM #w ORDER BY Changes DESC, CASE WHEN WidthAfter > TablesAfter THEN WidthAfter ELSE TablesAfter END DESC, ViewName;

-- 3. Control: table references really written in the text of each generated view (template, stable, month views; both branches).
--    A reference to arc.v_Calc*Eff is several tables (4 for the bindings), the generator counts 4 for each; the server's own limit is 256.
--    Stable views have NO table check in their generator, only a column check (1000).
IF @countText = 1
    SELECT o.name AS ViewName,
           CASE WHEN d.txt LIKE N'%rpt.usp_GenerateStableViews%' THEN 'stable'
                WHEN d.txt LIKE N'%rpt.usp_GenerateTemplateViews%' THEN 'template' ELSE 'month / other' END AS Kind,
           (SELECT COUNT(*) FROM sys.columns AS cc WHERE cc.object_id = o.object_id) AS ViewColumns,
           refs.Refs + 3 * eff.Eff AS TablesInText, LEN(d.txt) AS TextLength
      FROM sys.views AS o
     CROSS APPLY (SELECT OBJECT_DEFINITION(o.object_id) COLLATE Latin1_General_BIN2 AS txt) AS d
     CROSS APPLY (SELECT SUM((DATALENGTH(d.txt) - DATALENGTH(REPLACE(d.txt, p.v, N''))) / DATALENGTH(p.v)) AS Refs
                    FROM (VALUES (N'FROM doc.'), (N'JOIN doc.'), (N'FROM arc.'), (N'JOIN arc.'), (N'FROM cfg.'), (N'JOIN cfg.'),
                                 (N'FROM calc.'), (N'JOIN calc.'), (N'FROM wf.'), (N'JOIN wf.'), (N'FROM rpt.'), (N'JOIN rpt.'),
                                 (N'FROM dic.'), (N'JOIN dic.')) AS p(v)) AS refs
     CROSS APPLY (SELECT (DATALENGTH(d.txt) - DATALENGTH(REPLACE(d.txt, N' arc.v_Calc', N''))) / DATALENGTH(N' arc.v_Calc') AS Eff) AS eff
     WHERE o.schema_id = SCHEMA_ID(N'rpt') AND d.txt LIKE N'%rpt.usp_Generate%'
     ORDER BY TablesInText DESC, o.name;

DROP TABLE #w;
