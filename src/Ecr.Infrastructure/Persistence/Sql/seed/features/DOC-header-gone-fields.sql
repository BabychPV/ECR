-- DOC:header-gone-fields -- F380/N2: a header field that was being typed is not in the new version of the template
-- kz: a working translation, for the terminologist to check.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.header.goneFields', N'ru', N'В шапке больше нет этих полей, поэтому введённое в них не сохранено: {fields}'),
    (N'document.header.goneFields', N'kz', N'Тақырыптамада бұл өрістер енді жоқ, сондықтан оларға енгізілгені сақталмады: {fields}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.header.goneFields', N'en', N'The header no longer has these fields, so what you typed in them was not saved: {fields}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
