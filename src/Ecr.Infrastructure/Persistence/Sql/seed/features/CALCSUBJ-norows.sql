-- CALCSUBJ:norows ── ru/kz: прогін суб'єкта без жодного результату (integ-flert-methodologies) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0422.calcSubjectNoResults', N'ru', N'Расчёт {code} за {periodKey}: ни одна из {sourceRows} строк не дала результата (отклонено {rowsRejected}, без версии {rowsWithoutVersion}); прежние результаты периода остаются в силе.'),
    (N'err.ECR-CALC-0422.calcSubjectNoResults', N'kz', N'{code} есебі, {periodKey}: {sourceRows} жолдың ешқайсысы нәтиже бермеді (қабылданбады {rowsRejected}, нұсқасыз {rowsWithoutVersion}); кезеңнің бұрынғы нәтижелері күшінде қалады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:norows ── кінець секції ──

-- CALCSUBJ:norows ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0422.calcSubjectNoResults', N'en', N'Calculation {code} for {periodKey}: none of the {sourceRows} rows gave a result ({rowsRejected} rejected, {rowsWithoutVersion} without a version); the previous results of the period stay in force.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:norows ── кінець секції ──
