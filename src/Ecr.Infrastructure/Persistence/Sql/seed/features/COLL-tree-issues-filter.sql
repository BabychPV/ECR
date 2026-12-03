-- COLL:tree-issues-filter ── фільтр ⚠ дерева таблиць показує й таблиці з проблемами розрахунку; нові тексти ключа grid.tree.errorsOnly (en/ru/kz) ──
-- Нове значення наявного ключа: старе (випущене) значення -> нове; епілог оновлює, лише поки в базі стоїть старе.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'grid.tree.errorsOnly', N'en', N'Show only tables with errors', N'Show only tables with errors or calculation issues'),
    (N'grid.tree.errorsOnly', N'ru', N'Только таблицы с ошибками', N'Только таблицы с ошибками или проблемами расчёта'),
    (N'grid.tree.errorsOnly', N'kz', N'Тек қателері бар кестелер', N'Тек қателері немесе есептеу мәселелері бар кестелер')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- COLL:tree-issues-filter ── кінець секції ──