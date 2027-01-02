-- GAS:entry-uses -- E05: why a component, a flow or a version of a gas composition can't be deleted for good --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'registries.referenceKind.gasComposition', N'ru', N'Составы газа, в том числе прежние'),
    (N'registries.referenceKind.gasComposition', N'kz', N'Газ құрамдары, бұрынғыларын қоса')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'registries.referenceKind.gasComposition', N'en', N'Gas compositions, past ones too', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- GAS:entry-uses -- end --
