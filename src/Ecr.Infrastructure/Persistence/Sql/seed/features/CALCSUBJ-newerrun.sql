-- CALCSUBJ:newerrun ── ru/kz: старіший прогін суб'єкта не перезаписує новішого (fx-calc-subject-followups AC-3) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectNewerRun', N'ru', N'Период {periodKey} расчёта {code} уже рассчитан более новым прогоном: результаты этого прогона не записаны.'),
    (N'err.ECR-CALC-0409.calcSubjectNewerRun', N'kz', N'{code} есебінің {periodKey} кезеңін жаңарақ іске қосу есептеп қойған: бұл іске қосудың нәтижелері жазылмады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:newerrun ── кінець секції ──

-- CALCSUBJ:newerrun ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectNewerRun', N'en', N'Period {periodKey} of calculation {code} has already been calculated by a newer run: the results of this run were not written.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:newerrun ── кінець секції ──
