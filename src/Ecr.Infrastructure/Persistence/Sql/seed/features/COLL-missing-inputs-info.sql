-- COLL:missing-inputs-info ── ru/kz: нейтральна підказка «Required» на порожньому типі рядка без місячних даних; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.legend.requiredInfo', N'ru', N'Нужно, когда за месяц есть данные; данных нет — не ошибка'),
    (N'grid.legend.requiredInfo', N'kz', N'Айда деректер болғанда қажет; деректер жоқ — қате емес'),
    (N'grid.needsInput.hintInfo', N'ru', N'Нужно для методологии «{methodologies}», когда за месяц есть данные. Данных за месяц нет — строка не рассчитывается, это не ошибка'),
    (N'grid.needsInput.hintInfo', N'kz', N'Айда деректер болғанда «{methodologies}» әдістемесіне қажет. Ай бойынша деректер жоқ — жол есептелмейді, бұл қате емес')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:missing-inputs-info ── кінець секції ──
-- COLL:missing-inputs-info ── en: нейтральна підказка «Required» (рядок без місячних даних); ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.legend.requiredInfo', N'en', N'Needed when the month has data; no data - not an error', 1),
    (N'grid.needsInput.hintInfo', N'en', N'Needed by methodology “{methodologies}” when the month has data. There is no data for the month - the row is not calculated, this is not an error', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:missing-inputs-info ── кінець секції ──