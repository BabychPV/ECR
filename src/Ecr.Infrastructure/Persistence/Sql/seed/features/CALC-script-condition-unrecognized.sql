-- CALC:script-condition-unrecognized ── integ-ms-script-rules: умову `where` скрипта не розкладено на значення — чесна підказка ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.unmatchedRows.conditionUnrecognized', N'ru', N'Условие методологии не распознано, поэтому допустимые значения не перечислены: {condition}'),
    (N'document.unmatchedRows.conditionUnrecognized', N'kz', N'Әдістеме шарты танылмады, сондықтан рұқсат етілген мәндер көрсетілмеген: {condition}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.unmatchedRows.conditionUnrecognized', N'en', N'Methodology condition not recognised, so the accepted values are not listed: {condition}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:script-condition-unrecognized ── кінець секції ──
