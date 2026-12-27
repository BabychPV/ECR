-- SRC:outdated-draft -- a month calculated from source data that has changed since; dependents that could not be queued (en)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.sourceDataChanged', N'en', N'The sheet cannot be submitted: data of the source document changed after this sheet was last calculated. Choose "Recalculate" on this sheet, then submit it.', 1),
    (N'inspector.issues.calc.sourceOutdated.problem', N'en', N'Source data for {months} changed after the last calculation', 1),
    (N'inspector.issues.calc.sourceOutdated.why', N'en', N'The numbers of this period use older source data and cannot be submitted yet. Recalculate each sheet you are going to submit.', 1),
    (N'document.calcIssues.source.outdated.title', N'en', N'Source data for {months} changed after the last calculation — recalculate this period', 1),
    (N'inspector.issues.calc.sourceOutdatedClosed.problem', N'en', N'Source data for {months} changed after the last calculation, but this period is closed', 1),
    (N'inspector.issues.calc.sourceOutdatedClosed.why', N'en', N'The period keeps its previous numbers. To apply the source data, ask an administrator to extend the project window or reopen the period, then recalculate the document.', 1),
    (N'document.calcIssues.source.outdatedClosed.title', N'en', N'Source data for {months} changed after the last calculation, but this period is closed — ask an administrator to extend the project window or reopen the period', 1),
    (N'jobs.dependentsNotQueued', N'en', N'Document "{document}" is calculated, but the documents that use its data could not be queued for recalculation. Open each of them and choose "Recalculate".', 1),
    (N'jobs.dependentsNotQueuedMore', N'en', N'Document "{document}" is calculated, but the documents that use its data could not be queued for recalculation. Open each of them and choose "Recalculate". {message}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SRC:outdated-draft -- ru/kz
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.sourceDataChanged', N'ru', N'Лист нельзя подать: данные документа-источника изменились после последнего расчёта этого листа. Нажмите «Пересчитать» на этом листе и подайте его снова.'),
    (N'err.ECR-SUB-4221.sourceDataChanged', N'kz', N'Парақты тапсыруға болмайды: бұл парақ соңғы рет есептелгеннен кейін бастапқы құжаттың деректері өзгерді. Осы парақта «Қайта есептеу» түймесін басып, оны қайта тапсырыңыз.'),
    (N'inspector.issues.calc.sourceOutdated.problem', N'ru', N'Данные источника за {months} изменились после последнего расчёта'),
    (N'inspector.issues.calc.sourceOutdated.problem', N'kz', N'{months} үшін бастапқы деректер соңғы есептен кейін өзгерді'),
    (N'inspector.issues.calc.sourceOutdated.why', N'ru', N'Числа этого периода посчитаны по старым данным источника, подать их пока нельзя. Пересчитайте каждый лист, который собираетесь подать.'),
    (N'inspector.issues.calc.sourceOutdated.why', N'kz', N'Бұл кезеңнің сандары бастапқы құжаттың ескі деректерімен есептелген, оларды әзірге тапсыруға болмайды. Тапсыратын әр парақты қайта есептеңіз.'),
    (N'document.calcIssues.source.outdated.title', N'ru', N'Данные источника за {months} изменились после последнего расчёта — пересчитайте этот период'),
    (N'document.calcIssues.source.outdated.title', N'kz', N'{months} үшін бастапқы деректер соңғы есептен кейін өзгерді — осы кезеңді қайта есептеңіз'),
    (N'inspector.issues.calc.sourceOutdatedClosed.problem', N'ru', N'Данные источника за {months} изменились после последнего расчёта, но период закрыт'),
    (N'inspector.issues.calc.sourceOutdatedClosed.problem', N'kz', N'{months} үшін бастапқы деректер соңғы есептен кейін өзгерді, бірақ кезең жабық'),
    (N'inspector.issues.calc.sourceOutdatedClosed.why', N'ru', N'Период сохраняет прежние числа. Чтобы применить данные источника, попросите администратора продлить окно проекта или переоткрыть период, затем пересчитайте документ.'),
    (N'inspector.issues.calc.sourceOutdatedClosed.why', N'kz', N'Кезең бұрынғы сандарын сақтайды. Бастапқы деректерді қолдану үшін әкімшіден жоба терезесін ұзартуды немесе кезеңді қайта ашуды сұраңыз, содан кейін құжатты қайта есептеңіз.'),
    (N'document.calcIssues.source.outdatedClosed.title', N'ru', N'Данные источника за {months} изменились после последнего расчёта, но период закрыт — попросите администратора продлить окно проекта или переоткрыть период'),
    (N'document.calcIssues.source.outdatedClosed.title', N'kz', N'{months} үшін бастапқы деректер соңғы есептен кейін өзгерді, бірақ кезең жабық — әкімшіден жоба терезесін ұзартуды немесе кезеңді қайта ашуды сұраңыз'),
    (N'jobs.dependentsNotQueued', N'ru', N'Документ «{document}» пересчитан, но документы, использующие его данные, не удалось поставить в очередь на пересчёт. Откройте каждый из них и нажмите «Пересчитать».'),
    (N'jobs.dependentsNotQueued', N'kz', N'«{document}» құжаты есептелді, бірақ оның деректерін қолданатын құжаттарды қайта есептеу кезегіне қою мүмкін болмады. Олардың әрқайсысын ашып, «Қайта есептеу» түймесін басыңыз.'),
    (N'jobs.dependentsNotQueuedMore', N'ru', N'Документ «{document}» пересчитан, но документы, использующие его данные, не удалось поставить в очередь на пересчёт. Откройте каждый из них и нажмите «Пересчитать». {message}'),
    (N'jobs.dependentsNotQueuedMore', N'kz', N'«{document}» құжаты есептелді, бірақ оның деректерін қолданатын құжаттарды қайта есептеу кезегіне қою мүмкін болмады. Олардың әрқайсысын ашып, «Қайта есептеу» түймесін басыңыз. {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
