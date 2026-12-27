-- DOC:migrate-value-typed: words of the preview of a move: a cell a person fills in, and the name a month column is linked to
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.migrateValueTyped', N'en', N'Typed value', 1),
    (N'documents.migrateFieldMonthLink', N'en', N'Linked to the name', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.migrateValueTyped', N'ru', N'Ввод вручную'),
    (N'documents.migrateValueTyped', N'kz', N'Қолмен енгізу'),
    (N'documents.migrateFieldMonthLink', N'ru', N'Связан с именем'),
    (N'documents.migrateFieldMonthLink', N'kz', N'Байланысқан атауы')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
