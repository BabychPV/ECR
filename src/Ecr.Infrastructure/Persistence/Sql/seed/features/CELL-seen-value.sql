-- CELL:seen-value ── a save of another month's cell that does not say what the user saw there ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CELL-0409.reloadPage', N'en', N'Not saved: this page is out of date. Reload the page: your value will be offered again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CELL-0409.reloadPage', N'ru', N'Не сохранено: страница устарела. Обновите страницу: ваше значение будет предложено снова.'),
    (N'err.ECR-CELL-0409.reloadPage', N'kz', N'Сақталмады: бет ескірген. Бетті жаңартыңыз: мәніңіз қайта ұсынылады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CELL:seen-value ── end ──
