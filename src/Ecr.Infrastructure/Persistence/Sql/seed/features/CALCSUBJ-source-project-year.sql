-- CALCSUBJ:source-project-year ── ru/kz: проєкт-джерело документів розрахунку за роком періоду (project-window, етап 4, §7.7) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-4091', N'ru', N'Проект-источник документов расчёта недоступен'),
    (N'err.ECR-CALC-4091', N'kz', N'Есептің құжаттар көзі болатын жоба қолжетімсіз'),
    (N'err.ECR-CALC-4091.sourceProjectMissing', N'ru', N'Расчёт {code} за {periodKey} не запущен: на {year} год не задан проект-источник документов. Укажите проект этого года в настройках расчёта.'),
    (N'err.ECR-CALC-4091.sourceProjectMissing', N'kz', N'{code} есебі {periodKey} кезеңі үшін іске қосылмады: {year} жылға құжаттар көзі болатын жоба көрсетілмеген. Есеп баптауларында осы жылдың жобасын көрсетіңіз.'),
    (N'err.ECR-CALC-4091.sourceProjectArchived', N'ru', N'Расчёт {code} за {periodKey} не запущен: проект-источник документов {projectCode} на {year} год находится в архиве.'),
    (N'err.ECR-CALC-4091.sourceProjectArchived', N'kz', N'{code} есебі {periodKey} кезеңі үшін іске қосылмады: {year} жылға арналған құжаттар көзі болатын {projectCode} жобасы мұрағатта.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:source-project-year ── кінець секції ──

-- CALCSUBJ:source-project-year ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-4091', N'en', N'The source project of the calculation is not available', 1),
    (N'err.ECR-CALC-4091.sourceProjectMissing', N'en', N'Calculation {code} for {periodKey} did not run: no source project of documents is set for year {year}. Set the project of that year in the calculation settings.', 1),
    (N'err.ECR-CALC-4091.sourceProjectArchived', N'en', N'Calculation {code} for {periodKey} did not run: the source project of documents {projectCode} for year {year} is archived.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:source-project-year ── кінець секції ──
