-- COLL:missing-inputs-info ── ru/kz: нейтральна підказка «Required» на порожньому типі рядка без місячних даних; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.legend.requiredInfo', N'ru', N'Нужно, когда за период есть данные; данных нет — не ошибка'),
    (N'grid.legend.requiredInfo', N'kz', N'Кезеңде деректер болғанда қажет; деректер жоқ — қате емес'),
    (N'grid.needsInput.hintInfo', N'ru', N'Нужно для методологии «{methodologies}», когда за период есть данные. Данных за период нет — строка не рассчитывается, это не ошибка'),
    (N'grid.needsInput.hintInfo', N'kz', N'Кезеңде деректер болғанда «{methodologies}» әдістемесіне қажет. Кезең бойынша деректер жоқ — жол есептелмейді, бұл қате емес')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:missing-inputs-info ── кінець секції ──
-- COLL:missing-inputs-info ── en: нейтральна підказка «Required» (рядок без місячних даних); ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.legend.requiredInfo', N'en', N'Needed when the period has data; no data - not an error', 1),
    (N'grid.needsInput.hintInfo', N'en', N'Needed by methodology “{methodologies}” when the period has data. There is no data for the period - the row is not calculated, this is not an error', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:missing-inputs-info ── кінець секції ──