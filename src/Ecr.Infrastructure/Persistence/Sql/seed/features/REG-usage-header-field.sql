-- REG:usage-header-field -- F98: a field of the document header that reads a registry is one of its uses.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'usageKind.templateHeaderField', N'en', N'Header field of a template', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'usageKind.templateHeaderField', N'ru', N'Поле шапки шаблона'),
    (N'usageKind.templateHeaderField', N'kz', N'Үлгінің тақырып бөлігінің өрісі')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
