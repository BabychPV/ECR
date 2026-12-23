-- fx-filter-list-hides-filtered-columns: «+ Filter» doesn't offer a column that has a condition already, and says so to a person who looks for it.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.query.alreadyFiltered', N'en', N'Already filtered: {columns}. To change the condition, click its mark next to “Clear all”.', 1),
    (N'grid.query.allFiltered', N'en', N'Every column already has a filter. To change a condition, click its mark next to “Clear all”.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.query.alreadyFiltered', N'ru', N'Фильтр уже задан: {columns}. Чтобы изменить условие, нажмите на его метку рядом с «Очистить все».'),
    (N'grid.query.alreadyFiltered', N'kz', N'Сүзгі қойылған: {columns}. Шартты өзгерту үшін «Барлығын тазалау» жанындағы оның белгісін басыңыз.'),
    (N'grid.query.allFiltered', N'ru', N'Фильтр уже задан для всех столбцов. Чтобы изменить условие, нажмите на его метку рядом с «Очистить все».'),
    (N'grid.query.allFiltered', N'kz', N'Барлық бағандарға сүзгі қойылған. Шартты өзгерту үшін «Барлығын тазалау» жанындағы оның белгісін басыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
