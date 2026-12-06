-- UISTR:edit-language ── /admin/ui-strings: мова колонки перекладу, «змінено», «Повернути стандартне» (C-01) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'uiStrings.translationLanguage', N'en', N'Translation language', 1),
    (N'uiStrings.csvLanguage',         N'en', N'CSV language', 1),
    (N'uiStrings.changed',             N'en', N'changed', 1),
    (N'uiStrings.revert',              N'en', N'Revert to standard', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'uiStrings.translationLanguage', N'ru', N'Язык перевода'),
    (N'uiStrings.translationLanguage', N'kz', N'Аударма тілі'),
    (N'uiStrings.csvLanguage',         N'ru', N'Язык CSV'),
    (N'uiStrings.csvLanguage',         N'kz', N'CSV тілі'),
    (N'uiStrings.changed',             N'ru', N'изменено'),
    (N'uiStrings.changed',             N'kz', N'өзгертілген'),
    (N'uiStrings.revert',              N'ru', N'Вернуть стандартное'),
    (N'uiStrings.revert',              N'kz', N'Стандартқа қайтару')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- UISTR:edit-language ── кінець секції ──
