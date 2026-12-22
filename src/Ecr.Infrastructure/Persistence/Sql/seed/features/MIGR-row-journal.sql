-- MIGR:row-journal -- ru/kz: sheet log entries of rows changed by a template version migration --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.VersionMigration', N'ru', N'Перенос на новую версию шаблона'),
    (N'audit.originLabel.VersionMigration', N'kz', N'Үлгінің жаңа нұсқасына көшіру'),
    (N'inspector.rowRestored', N'ru', N'Строка восстановлена'),
    (N'inspector.rowRestored', N'kz', N'Жол қалпына келтірілді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- MIGR:row-journal -- end of section --

-- MIGR:row-journal -- en; ru/kz above --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.VersionMigration', N'en', N'Template version migration', 1),
    (N'inspector.rowRestored', N'en', N'Row restored', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- MIGR:row-journal -- end of section --
