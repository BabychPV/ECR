-- UI:recalculated-state: what stands in the grid instead of «Recalculated» while the old numbers are still there (#1502)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.recalculatedHeld', N'en', N'Recalculated: the new numbers appear when you finish typing', 1),
    (N'grid.recalculatedNotRead', N'en', N'Recalculated, but the new numbers could not be read: press Retry', 1)
  ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.recalculatedHeld', N'ru', N'Пересчитано: новые числа появятся, когда вы закончите ввод'),
    (N'grid.recalculatedHeld', N'kz', N'Қайта есептелді: жаңа сандар енгізуді аяқтағанда көрінеді'),
    (N'grid.recalculatedNotRead', N'ru', N'Пересчитано, но новые числа прочитать не удалось: нажмите «Повторить»'),
    (N'grid.recalculatedNotRead', N'kz', N'Қайта есептелді, бірақ жаңа сандарды оқу мүмкін болмады: «Қайталау» түймесін басыңыз')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
