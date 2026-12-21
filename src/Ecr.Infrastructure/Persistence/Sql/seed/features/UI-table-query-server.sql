-- COLL:ui-table-query-server ── en: doc-server-paging PR 4 - set filter list cut to Documents:Paging:DistinctCap (owner decision 21.12) and the 422 of a server query on a column outside the reader's view ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.query.distinctTruncated', N'en', N'Showing {shown} of {total}, refine by search', 1),
    (N'err.ECR-REQ-0422.tableQueryColumn', N'en', N'This column cannot be used to filter or sort the table.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:ui-table-query-server ── end of section ──

-- COLL:ui-table-query-server ── ru/kz of the same keys ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.query.distinctTruncated', N'ru', N'Показано {shown} из {total}, уточните поиском'),
    (N'grid.query.distinctTruncated', N'kz', N'{total} ішінен {shown} көрсетілді, іздеу арқылы нақтылаңыз'),
    (N'err.ECR-REQ-0422.tableQueryColumn', N'ru', N'По этому столбцу нельзя фильтровать или сортировать таблицу.'),
    (N'err.ECR-REQ-0422.tableQueryColumn', N'kz', N'Бұл баған бойынша кестені сүзуге немесе сұрыптауға болмайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:ui-table-query-server ── end of section ──
