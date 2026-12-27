-- DOC:migrate-number-without-formula -- the preview names the calculated numbers that go with their formula: ru/kz (kz to be checked) --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.migrateKindNumberWithoutFormula', N'ru', N'Формулы больше нет: рассчитанные числа будут убраны'),
    (N'documents.migrateKindNumberWithoutFormula', N'kz', N'Формула енді жоқ: есептелген сандар алынады')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.migrateKindNumberWithoutFormula', N'en', N'No formula any more: the calculated numbers will be removed', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
