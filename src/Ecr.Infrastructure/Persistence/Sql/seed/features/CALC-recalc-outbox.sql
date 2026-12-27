-- CALC:recalc-outbox ── ru/kz integ-recalc-self-heal: what a delayed recalculation did not do as asked, and a publish that queues later ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.recalcApprovedLater', N'ru', N'Период {period} не пересчитан: его утвердили уже после того, как был подтверждён пересчёт утверждённых. Утверждённые числа не изменены. Если пересчёт нужен, откройте лист-источник и подтвердите его ещё раз.'),
    (N'jobs.recalcApprovedLater', N'kz', N'{period} кезеңі қайта есептелмеді: ол бекітілгендерді қайта есептеу расталғаннан кейін бекітілген. Бекітілген сандар өзгерген жоқ. Қайта есептеу қажет болса, дереккөз парағын ашып, оны тағы бір рет растаңыз.'),
    (N'jobs.registryImpactDoneWithoutApproved', N'ru', N'Утверждённые зависимые периоды не пересчитаны: после подтверждения изменились утверждения или прошло слишком много времени. Если это всё ещё нужно, откройте лист-источник и подтвердите пересчёт утверждённых заново. Остальные: поставлено {queued}, пропущено {skipped}.'),
    (N'jobs.registryImpactDoneWithoutApproved', N'kz', N'Бекітілген тәуелді кезеңдер қайта есептелмеді: растаудан кейін бекітулер өзгерді немесе тым көп уақыт өтті. Бұл әлі қажет болса, дереккөз парағын ашып, бекітілгендерді қайта есептеуді қайтадан растаңыз. Қалғандары: қойылды {queued}, өткізілді {skipped}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:recalc-outbox ── кінець секції ──

-- CALC:recalc-outbox ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.recalcApprovedLater', N'en', N'Period {period} was not recalculated: it was approved after the recalculation of approved periods had been confirmed. The approved numbers are unchanged. If the recalculation is needed, open the source sheet and confirm it again.', 1),
    (N'jobs.registryImpactDoneWithoutApproved', N'en', N'The approved dependent periods were not recalculated: approvals changed after the confirmation, or too much time passed. If it is still needed, open the source sheet and confirm the recalculation of the approved periods again. The others: queued {queued}, skipped {skipped}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:recalc-outbox ── кінець секції ──

-- CALC:recalc-outbox ── changed texts of existing keys: a publish now plans the recalculation and queues it after the response ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'methodologies.recalcQueued', N'en', N'Recalculation queued: periods {periods}, jobs {jobs}.', N'The recalculation is being queued: periods {periods}, jobs {jobs}. Closed and approved periods are skipped. The progress is in the list of jobs.'),
    (N'methodologies.recalcQueued', N'ru', N'Перерасчёт поставлен в очередь: периодов {periods}, заданий {jobs}.', N'Перерасчёт ставится в очередь: периодов {periods}, заданий {jobs}. Закрытые и утверждённые периоды пропускаются. Ход — в списке заданий.'),
    (N'methodologies.recalcQueued', N'kz', N'Қайта есептеу кезекке қойылды: кезеңдер {periods}, тапсырмалар {jobs}.', N'Қайта есептеу кезекке қойылуда: кезеңдер {periods}, тапсырмалар {jobs}. Жабық және бекітілген кезеңдер өткізіледі. Барысы — тапсырмалар тізімінде.'),
    (N'methodologies.recalcFailed', N'en', N'The recalculation could not be queued. Recalculate the affected documents manually.', N'The recalculation could not be queued yet. The system tries again by itself; if the numbers stay old, recalculate the affected documents manually.'),
    (N'methodologies.recalcFailed', N'ru', N'Перерасчёт не удалось поставить в очередь. Пересчитайте затронутые документы вручную.', N'Перерасчёт пока не удалось поставить в очередь. Система повторит это сама; если числа останутся старыми, пересчитайте затронутые документы вручную.'),
    (N'methodologies.recalcFailed', N'kz', N'Қайта есептеуді кезекке қою мүмкін болмады. Қатысты құжаттарды қолмен қайта есептеңіз.', N'Қайта есептеуді әзірге кезекке қою мүмкін болмады. Жүйе мұны өзі қайталайды; сандар ескі болып қалса, қатысты құжаттарды қолмен қайта есептеңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- CALC:recalc-outbox ── кінець секції ──
