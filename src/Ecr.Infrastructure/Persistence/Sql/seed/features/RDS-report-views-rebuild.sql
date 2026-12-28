-- RDS:report-views-rebuild -- F336: the page of the report datasets, the preview, the check `reportdatasets` and the job say that the report views are
-- being rebuilt, or that the last rebuild did not finish. kz: working translation, for the terminologist to verify.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'reportDatasets.views.rebuilding', N'en', N'The report views have been rebuilding since {time}. Until this ends, new documents may be missing in: {codes}.', 1),
    (N'reportDatasets.views.rebuildFailed', N'en', N'The last rebuild of the report views did not finish ({time}). New documents may be missing in: {codes}. On the page Jobs an administrator sees the reason and can restart it.', 1),
    (N'reportDatasets.preview.viewsRebuilding', N'en', N'The report views these rows come from have been rebuilding since {time}. New documents may be missing here; show the rows again later.', 1),
    (N'reportDatasets.preview.viewsRebuildFailed', N'en', N'The last rebuild of the report views these rows come from did not finish ({time}). New documents may be missing here. On the page Jobs an administrator sees the reason and can restart it.', 1),
    (N'health.reportdatasets.rebuilding', N'en', N'The report views are being rebuilt; until this ends, new documents may be missing in report datasets: {views}.', 1),
    (N'health.reportdatasets.rebuildFailed', N'en', N'The last rebuild of the report views did not finish, so new documents may be missing in report datasets: {views}. Open the page Jobs, read why the job of the report views failed, and restart it.', 1),
    (N'jobs.reportViews.older', N'en', N'The views that reports read are ready. Building the views of single template versions.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'reportDatasets.views.rebuilding', N'ru', N'Представления отчётов перестраиваются с {time}. Пока это не закончится, новых документов может не быть в наборах: {codes}.'),
    (N'reportDatasets.views.rebuilding', N'kz', N'Есеп көріністері {time} бастап қайта құрылуда. Бұл аяқталғанша мына жиынтықтарда жаңа құжаттар болмауы мүмкін: {codes}.'),
    (N'reportDatasets.views.rebuildFailed', N'ru', N'Последняя перестройка представлений отчётов не завершилась ({time}). Новых документов может не быть в наборах: {codes}. На странице «Задачи» администратор увидит причину и сможет запустить её снова.'),
    (N'reportDatasets.views.rebuildFailed', N'kz', N'Есеп көріністерін соңғы қайта құру аяқталмады ({time}). Мына жиынтықтарда жаңа құжаттар болмауы мүмкін: {codes}. «Тапсырмалар» бетінде әкімші себебін көріп, оны қайта іске қоса алады.'),
    (N'reportDatasets.preview.viewsRebuilding', N'ru', N'Представления отчётов, из которых взяты эти строки, перестраиваются с {time}. Новых документов здесь может не быть; покажите строки ещё раз позже.'),
    (N'reportDatasets.preview.viewsRebuilding', N'kz', N'Осы жолдар алынған есеп көріністері {time} бастап қайта құрылуда. Мұнда жаңа құжаттар болмауы мүмкін; жолдарды кейінірек қайта көрсетіңіз.'),
    (N'reportDatasets.preview.viewsRebuildFailed', N'ru', N'Последняя перестройка представлений отчётов, из которых взяты эти строки, не завершилась ({time}). Новых документов здесь может не быть. На странице «Задачи» администратор увидит причину и сможет запустить её снова.'),
    (N'reportDatasets.preview.viewsRebuildFailed', N'kz', N'Осы жолдар алынған есеп көріністерін соңғы қайта құру аяқталмады ({time}). Мұнда жаңа құжаттар болмауы мүмкін. «Тапсырмалар» бетінде әкімші себебін көріп, оны қайта іске қоса алады.'),
    (N'health.reportdatasets.rebuilding', N'ru', N'Представления отчётов перестраиваются; пока это не закончится, новых документов может не быть в отчётных наборах: {views}.'),
    (N'health.reportdatasets.rebuilding', N'kz', N'Есеп көріністері қайта құрылуда; бұл аяқталғанша есептік жиынтықтарда жаңа құжаттар болмауы мүмкін: {views}.'),
    (N'health.reportdatasets.rebuildFailed', N'ru', N'Последняя перестройка представлений отчётов не завершилась, поэтому новых документов может не быть в отчётных наборах: {views}. Откройте страницу «Задачи», посмотрите причину отказа задачи представлений отчётов и запустите её снова.'),
    (N'health.reportdatasets.rebuildFailed', N'kz', N'Есеп көріністерін соңғы қайта құру аяқталмады, сондықтан есептік жиынтықтарда жаңа құжаттар болмауы мүмкін: {views}. «Тапсырмалар» бетін ашып, есеп көріністері тапсырмасының неге сәтсіз болғанын қараңыз да, оны қайта іске қосыңыз.'),
    (N'jobs.reportViews.older', N'ru', N'Представления, которые читают отчёты, готовы. Строятся представления отдельных версий шаблона.'),
    (N'jobs.reportViews.older', N'kz', N'Есептер оқитын көріністер дайын. Үлгінің жеке нұсқаларының көріністері құрылуда.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
