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
IF OBJECT_ID('tempdb..#v') IS NOT NULL DROP TABLE #v;

-- The texts go to a temporary table first: an aggregate over an outer reference and a second column is refused (Msg 8124).
SELECT o.object_id AS ViewId, o.name AS ViewName, OBJECT_DEFINITION(o.object_id) COLLATE Latin1_General_BIN2 AS txt
  INTO #v
  FROM sys.views AS o
 WHERE @countText = 1 AND o.schema_id = SCHEMA_ID(N'rpt');

IF @countText = 1
    WITH counted AS (
        SELECT v.ViewId, SUM((DATALENGTH(v.txt) - DATALENGTH(REPLACE(v.txt, p.pattern, N''))) / DATALENGTH(p.pattern) * p.weight) AS TablesInText
          FROM #v AS v
         CROSS JOIN (VALUES (N'FROM doc.', 1), (N'JOIN doc.', 1), (N'FROM arc.', 1), (N'JOIN arc.', 1), (N'FROM cfg.', 1), (N'JOIN cfg.', 1),
                            (N'FROM calc.', 1), (N'JOIN calc.', 1), (N'FROM wf.', 1), (N'JOIN wf.', 1), (N'FROM rpt.', 1), (N'JOIN rpt.', 1),
                            (N'FROM dic.', 1), (N'JOIN dic.', 1), (N' arc.v_Calc', 3)) AS p(pattern, weight)
         GROUP BY v.ViewId)
    SELECT v.ViewName,
           CASE WHEN v.txt LIKE N'%rpt.usp_GenerateStableViews%' THEN 'stable'
                WHEN v.txt LIKE N'%rpt.usp_GenerateTemplateViews%' THEN 'template' ELSE 'month / other' END AS Kind,
           (SELECT COUNT(*) FROM sys.columns AS cc WHERE cc.object_id = v.ViewId) AS ViewColumns,
           c.TablesInText, LEN(v.txt) AS TextLength
      FROM #v AS v
      JOIN counted AS c ON c.ViewId = v.ViewId
     WHERE v.txt LIKE N'%rpt.usp_Generate%'
     ORDER BY c.TablesInText DESC, v.ViewName;

DROP TABLE #v;
DROP TABLE #w;
