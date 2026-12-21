-- CALC:publish-recalc-outcome ── ru/kz fx-publish-failed-run-counts: what a methodology publish queued for recalculation ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'methodologies.recalcQueued', N'ru', N'Перерасчёт поставлен в очередь: рассчитанных периодов — {periods} (заданий: {jobs}).'),
    (N'methodologies.recalcQueued', N'kz', N'Қайта есептеу кезекке қойылды: есептелген кезеңдер — {periods} (тапсырмалар: {jobs}).'),
    (N'methodologies.recalcNone', N'ru', N'Рассчитанных периодов этой версии для перерасчёта нет.'),
    (N'methodologies.recalcNone', N'kz', N'Бұл нұсқаның қайта есептелетін есептелген кезеңдері жоқ.'),
    (N'methodologies.recalcFailedPeriods', N'ru', N'Перерасчёт не удалось поставить в очередь для периодов: {periods}. Пересчитайте эти документы вручную.'),
    (N'methodologies.recalcFailedPeriods', N'kz', N'Қайта есептеуді кезекке қою мүмкін болмаған кезеңдер: {periods}. Бұл құжаттарды қолмен қайта есептеңіз.'),
    (N'methodologies.recalcFailed', N'ru', N'Перерасчёт не удалось поставить в очередь. Пересчитайте затронутые документы вручную.'),
    (N'methodologies.recalcFailed', N'kz', N'Қайта есептеуді кезекке қою мүмкін болмады. Қатысты құжаттарды қолмен қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:publish-recalc-outcome ── кінець секції ──

-- CALC:publish-recalc-outcome ── en fx-publish-failed-run-counts: what a methodology publish queued for recalculation ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'methodologies.recalcQueued', N'en', N'Recalculation queued: {periods} calculated periods ({jobs} jobs).', 1),
    (N'methodologies.recalcNone', N'en', N'No calculated periods of this version to recalculate.', 1),
    (N'methodologies.recalcFailedPeriods', N'en', N'Recalculation could not be queued for {periods} periods. Recalculate those documents manually.', 1),
    (N'methodologies.recalcFailed', N'en', N'The recalculation could not be queued. Recalculate the affected documents manually.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:publish-recalc-outcome ── кінець секції ──
