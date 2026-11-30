-- COLL:land-doc-delete-closed-period ── ru/kz: заголовок відмови видалення документа з даними закритого періоду (раніше — «Документ подан»); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-0409.deleteClosedPeriod.title', N'ru', N'В документе есть данные закрытого периода'),
    (N'err.ECR-DOC-0409.deleteClosedPeriod.title', N'kz', N'Құжатта жабық кезеңнің деректері бар')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:land-doc-delete-closed-period ── кінець секції ──
-- COLL:land-doc-delete-closed-period ── en: той самий заголовок; ru/kz — порцією COLL:land-doc-delete-closed-period вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-0409.deleteClosedPeriod.title', N'en', N'The document has data in a closed period', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:land-doc-delete-closed-period ── кінець секції ──