-- COLL:ui-table-query-server ── en: doc-server-paging PR 4 - set filter list cut to Documents:Paging:DistinctCap (owner decision 21.12) and the 422s of a server query ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.query.distinctTruncated', N'en', N'Showing {shown} of {total}, refine by search', 1),
    (N'err.ECR-REQ-0422.tableQueryColumn', N'en', N'This column cannot be used to filter or sort the table.', 1),
    (N'err.ECR-REQ-0422.tableQueryInvalid', N'en', N'The filter or sort is not valid: check the condition and the direction.', 1),
    (N'err.ECR-REQ-0422.tableQueryTooLarge', N'en', N'Too many conditions, sort levels or values in one filter. The limit is {max}.', 1),
    (N'err.ECR-REQ-0422.tableQuerySearchTooLong', N'en', N'The search text is too long. The limit is {max} characters.', 1)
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
    (N'err.ECR-REQ-0422.tableQueryColumn', N'kz', N'Бұл баған бойынша кестені сүзуге немесе сұрыптауға болмайды.'),
    (N'err.ECR-REQ-0422.tableQueryInvalid', N'ru', N'Недопустимый фильтр или сортировка: проверьте условие и направление.'),
    (N'err.ECR-REQ-0422.tableQueryInvalid', N'kz', N'Сүзгі немесе сұрыптау жарамсыз: шартты және бағытты тексеріңіз.'),
    (N'err.ECR-REQ-0422.tableQueryTooLarge', N'ru', N'Слишком много условий, уровней сортировки или значений в одном фильтре. Предел — {max}.'),
    (N'err.ECR-REQ-0422.tableQueryTooLarge', N'kz', N'Бір сүзгіде шарттар, сұрыптау деңгейлері немесе мәндер тым көп. Шегі — {max}.'),
    (N'err.ECR-REQ-0422.tableQuerySearchTooLong', N'ru', N'Слишком длинный текст поиска. Предел — {max} символов.'),
    (N'err.ECR-REQ-0422.tableQuerySearchTooLong', N'kz', N'Іздеу мәтіні тым ұзын. Шегі — {max} таңба.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:ui-table-query-server ── end of section ──
