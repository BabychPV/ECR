-- MYTASKS:approval-show-all ── «Awaiting my approval 10» і дві згорнуті картки (C-09): кнопка розгортає всі групи ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'myTasks.approval.showAll',     N'en', N'Show all {count}', 1),
    (N'myTasks.approval.collapseAll', N'en', N'Collapse groups', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'myTasks.approval.showAll',     N'ru', N'Показать все {count}'),
    (N'myTasks.approval.showAll',     N'kz', N'Барлығын көрсету: {count}'),
    (N'myTasks.approval.collapseAll', N'ru', N'Свернуть группы'),
    (N'myTasks.approval.collapseAll', N'kz', N'Топтарды жию')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- MYTASKS:approval-show-all ── кінець секції ──
