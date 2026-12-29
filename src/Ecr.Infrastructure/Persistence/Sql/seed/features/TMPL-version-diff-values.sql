-- TMPL:version-diff-values: a column that need not be filled in, in the comparison of two versions of a template
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'version.diffOptional', N'en', N'Optional', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'version.diffOptional', N'ru', N'Необязательный'),
    (N'version.diffOptional', N'kz', N'Міндетті емес')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
