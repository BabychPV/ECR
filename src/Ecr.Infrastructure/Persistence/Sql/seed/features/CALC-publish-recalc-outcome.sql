-- CALC:publish-recalc-outcome ── ru/kz fx-publish-failed-run-counts: what a methodology publish queued for recalculation ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'methodologies.recalcQueued', N'ru', N'Перерасчёт ставится в очередь: периодов {periods}, заданий {jobs}. Закрытые и утверждённые периоды пропускаются. Ход — в списке заданий.'),
    (N'methodologies.recalcQueued', N'kz', N'Қайта есептеу кезекке қойылуда: кезеңдер {periods}, тапсырмалар {jobs}. Жабық және бекітілген кезеңдер өткізіледі. Барысы — тапсырмалар тізімінде.'),
    (N'methodologies.recalcNone', N'ru', N'Рассчитанных периодов этой версии для перерасчёта нет.'),
    (N'methodologies.recalcNone', N'kz', N'Бұл нұсқаның қайта есептелетін есептелген кезеңдері жоқ.'),
    (N'methodologies.recalcFailedPeriods', N'ru', N'Перерасчёт не удалось поставить в очередь для периодов: {periods}. Пересчитайте эти документы вручную.'),
    (N'methodologies.recalcFailedPeriods', N'kz', N'Қайта есептеуді кезекке қою мүмкін болмаған кезеңдер: {periods}. Бұл құжаттарды қолмен қайта есептеңіз.'),
    (N'methodologies.recalcFailed', N'ru', N'Перерасчёт пока не удалось поставить в очередь. Система повторит это сама; если числа останутся старыми, пересчитайте затронутые документы вручную.'),
    (N'methodologies.recalcFailed', N'kz', N'Қайта есептеуді әзірге кезекке қою мүмкін болмады. Жүйе мұны өзі қайталайды; сандар ескі болып қалса, қатысты құжаттарды қолмен қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:publish-recalc-outcome ── кінець секції ──

-- CALC:publish-recalc-outcome ── en fx-publish-failed-run-counts: what a methodology publish queued for recalculation ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'methodologies.recalcQueued', N'en', N'The recalculation is being queued: periods {periods}, jobs {jobs}. Closed and approved periods are skipped. The progress is in the list of jobs.', 1),
    (N'methodologies.recalcNone', N'en', N'No calculated periods of this version to recalculate.', 1),
    (N'methodologies.recalcFailedPeriods', N'en', N'Recalculation could not be queued: periods {periods}. Recalculate those documents manually.', 1),
    (N'methodologies.recalcFailed', N'en', N'The recalculation could not be queued yet. The system tries again by itself; if the numbers stay old, recalculate the affected documents manually.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:publish-recalc-outcome ── кінець секції ──
