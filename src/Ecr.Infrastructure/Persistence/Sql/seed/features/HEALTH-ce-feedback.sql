-- HEALTH:ce-feedback -- F139: label of the field `ceFeedbackForExpressions` of /health/db. kz: working translation, for the terminologist to verify.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.database.ceFeedbackForExpressions', N'en', N'Cardinality feedback for expressions (CE_FEEDBACK_FOR_EXPRESSIONS)', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.database.ceFeedbackForExpressions', N'ru', N'Обратная связь по оценке строк для выражений (CE_FEEDBACK_FOR_EXPRESSIONS)'),
    (N'health.database.ceFeedbackForExpressions', N'kz', N'Өрнектер үшін жол санын бағалаудың кері байланысы (CE_FEEDBACK_FOR_EXPRESSIONS)')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
