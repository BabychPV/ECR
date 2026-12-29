-- WF:recall-label ── «Recall» у меню More: зрозуміла назва + опис (людина 17.12). Нові бази беруть нове значення з
-- 00-prelude.sql / CATALOG-en-base.sql / D6-decide-month.sql; епілог оновлює наявні, лише поки там старе значення. ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.recallMenuHint', N'en', N'Returns your submitted period to draft while no approver has signed yet.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.recallMenuHint', N'ru', N'Возвращает отправленный вами период в черновик, пока ни один согласующий не подписал.'),
    (N'workflow.recallMenuHint', N'kz', N'Жіберген кезеңіңізді ешбір келісуші қол қоймай тұрып нобайға қайтарады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'workflow.recall', N'en', N'Recall', N'Recall submission'),
    (N'workflow.recall', N'ru', N'Отозвать', N'Отозвать подачу'),
    (N'workflow.recall', N'kz', N'Кері алу', N'Тапсыруды кері алу'),
    (N'workflow.recallPeriod', N'en', N'Recall: {period}', N'Recall submission: {period}'),
    (N'workflow.recallPeriod', N'ru', N'Отозвать: {period}', N'Отозвать подачу: {period}'),
    (N'workflow.recallPeriod', N'kz', N'Кері алу: {period}', N'Тапсыруды кері алу: {period}')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- WF:recall-label ── кінець секції ──
