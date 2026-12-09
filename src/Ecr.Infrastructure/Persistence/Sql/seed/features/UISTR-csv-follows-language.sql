-- UISTR:csv-follows-language ── /admin/ui-strings: CSV діє на мову перекладу зі сторінки, окремого вибору мови CSV немає ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'uiStrings.exportCsvLang',    N'en', N'Export CSV ({language})', 1),
    (N'uiStrings.importCsvLang',    N'en', N'Import CSV… ({language})', 1),
    (N'uiStrings.csvChooseLanguage', N'en', N'Choose a translation language to export or import CSV', 1),
    (N'uiStrings.importLanguage',   N'en', N'The file will be written to language: {language}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'uiStrings.exportCsvLang',    N'ru', N'Экспорт CSV ({language})'),
    (N'uiStrings.exportCsvLang',    N'kz', N'CSV экспорттау ({language})'),
    (N'uiStrings.importCsvLang',    N'ru', N'Импорт CSV… ({language})'),
    (N'uiStrings.importCsvLang',    N'kz', N'CSV импорттау… ({language})'),
    (N'uiStrings.csvChooseLanguage', N'ru', N'Выберите язык перевода, чтобы экспортировать или импортировать CSV'),
    (N'uiStrings.csvChooseLanguage', N'kz', N'CSV экспорттау немесе импорттау үшін аударма тілін таңдаңыз'),
    (N'uiStrings.importLanguage',   N'ru', N'Файл будет записан в язык: {language}'),
    (N'uiStrings.importLanguage',   N'kz', N'Файл мына тілге жазылады: {language}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- UISTR:csv-follows-language ── кінець секції ──

-- UISTR:csv-follows-language ── прибраний ключ: окремий селектор «CSV language» прибрано ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'uiStrings.csvLanguage', N'en', N'CSV language'),
    (N'uiStrings.csvLanguage', N'ru', N'Язык CSV'),
    (N'uiStrings.csvLanguage', N'kz', N'CSV тілі')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
