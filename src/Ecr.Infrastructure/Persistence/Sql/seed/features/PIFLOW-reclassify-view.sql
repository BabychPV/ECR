-- PIFLOW:reclassify-view ── fx-reclassify-detect-views (рішення людини 16.12): причина «view» у вікні «Classify existing entities» ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piflow.reasonView', N'en', N'The source catalog lists it as a view, not an element.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piflow.reasonView', N'ru', N'В каталоге источника это представление, а не элемент.'),
    (N'piflow.reasonView', N'kz', N'Дереккөз каталогында бұл элемент емес, көрініс.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIFLOW:reclassify-view ── кінець секції ──
