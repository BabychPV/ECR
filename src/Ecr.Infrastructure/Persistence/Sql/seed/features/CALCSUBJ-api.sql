-- CALCSUBJ:api ── ru/kz: розрахунки без документа (integ-calc-subject, DESIGN-pi-composition-methodology §4): відмови API і назва задачі ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectPeriodApproved', N'ru', N'Период {periodKey} расчёта {code} согласован: результаты не меняются.'),
    (N'err.ECR-CALC-0409.calcSubjectPeriodApproved', N'kz', N'{code} есебінің {periodKey} кезеңі келісілген: нәтижелер өзгермейді.'),
    (N'err.ECR-CALC-0409.calcSubjectNotCalculated', N'ru', N'Период {periodKey} расчёта {code} ещё не рассчитан: согласовывать нечего.'),
    (N'err.ECR-CALC-0409.calcSubjectNotCalculated', N'kz', N'{code} есебінің {periodKey} кезеңі әлі есептелмеген: келісетін ештеңе жоқ.'),
    (N'err.ECR-CALC-0409.calcSubjectInactive', N'ru', N'Расчёт {code} отключён.'),
    (N'err.ECR-CALC-0409.calcSubjectInactive', N'kz', N'{code} есебі өшірілген.'),
    (N'err.ECR-CALC-0404.calcSubject', N'ru', N'Расчёт {calcSubjectId} не найден.'),
    (N'err.ECR-CALC-0404.calcSubject', N'kz', N'{calcSubjectId} есебі табылмады.'),
    (N'err.ECR-CALC-0422.calcSubjectPeriodKey', N'ru', N'Период {periodKey} не является месяцем ГГГГММ.'),
    (N'err.ECR-CALC-0422.calcSubjectPeriodKey', N'kz', N'{periodKey} кезеңі ЖЖЖЖАА айы емес.'),
    (N'err.ECR-CALC-0422.calcSubjectSourceColumn', N'ru', N'Запрос расчёта {code} не вернул колонку {column}.'),
    (N'err.ECR-CALC-0422.calcSubjectSourceColumn', N'kz', N'{code} есебінің сұрауы {column} бағанын қайтармады.'),
    (N'err.ECR-CALC-0422.calcSubjectSourceTruncated', N'ru', N'Источник расчёта {code} вернул больше {max} строк за период: данные неполные.'),
    (N'err.ECR-CALC-0422.calcSubjectSourceTruncated', N'kz', N'{code} есебінің көзі кезеңге {max} жолдан көп қайтарды: деректер толық емес.'),
    (N'err.ECR-CALC-0422.calcSubjectEngine', N'ru', N'Версия методики {methodologyVersionId} не на движке скриптов: расчёт без документа считает только скрипты.'),
    (N'err.ECR-CALC-0422.calcSubjectEngine', N'kz', N'{methodologyVersionId} әдістеме нұсқасы скрипт қозғалтқышында емес: құжатсыз есеп тек скрипттерді есептейді.'),
    (N'jobs.kind.calcSubjectRun', N'ru', N'Расчёт без документа'),
    (N'jobs.kind.calcSubjectRun', N'kz', N'Құжатсыз есеп')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:api ── кінець секції ──

-- CALCSUBJ:api ── en: розрахунки без документа; ru/kz — порцією CALCSUBJ:api вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectPeriodApproved', N'en', N'Period {periodKey} of calculation {code} is approved: its results do not change.', 1),
    (N'err.ECR-CALC-0409.calcSubjectNotCalculated', N'en', N'Period {periodKey} of calculation {code} has not been calculated yet: there is nothing to approve.', 1),
    (N'err.ECR-CALC-0409.calcSubjectInactive', N'en', N'Calculation {code} is switched off.', 1),
    (N'err.ECR-CALC-0404.calcSubject', N'en', N'Calculation {calcSubjectId} was not found.', 1),
    (N'err.ECR-CALC-0422.calcSubjectPeriodKey', N'en', N'Period {periodKey} is not a YYYYMM month.', 1),
    (N'err.ECR-CALC-0422.calcSubjectSourceColumn', N'en', N'The query of calculation {code} did not return column {column}.', 1),
    (N'err.ECR-CALC-0422.calcSubjectSourceTruncated', N'en', N'The source of calculation {code} returned more than {max} rows for the period: the data is incomplete.', 1),
    (N'err.ECR-CALC-0422.calcSubjectEngine', N'en', N'Methodology version {methodologyVersionId} is not on the script engine: a calculation without a document runs scripts only.', 1),
    (N'jobs.kind.calcSubjectRun', N'en', N'Calculation without a document', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:api ── кінець секції ──
