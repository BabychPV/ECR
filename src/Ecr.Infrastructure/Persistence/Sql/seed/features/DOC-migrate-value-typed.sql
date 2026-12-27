-- DOC:migrate-value-typed: a cell a person fills in, in the preview of a move to a version where a formula fills it in
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.migrateValueTyped', N'en', N'Typed value', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.migrateValueTyped', N'ru', N'Ввод вручную'),
    (N'documents.migrateValueTyped', N'kz', N'Қолмен енгізу')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
