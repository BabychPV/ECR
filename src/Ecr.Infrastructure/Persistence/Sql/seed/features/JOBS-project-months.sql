-- JOBS-project-months ── ru/kz: name of the job that queues the opened or migrated months of a project ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.kind.projectMonthsRecalculation', N'ru', N'Постановка документов проекта на пересчёт'),
    (N'jobs.kind.projectMonthsRecalculation', N'kz', N'Жоба құжаттарын қайта есептеуге қою'),
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'ru', N'Не удалось поставить на пересчёт часть документов проекта «{projectId}» ({documents}): {documentIds}. Пока они не пересчитаны, их числа могут быть устаревшими. Запустите задачу ещё раз; если ошибка повторится, сообщите администратору.'),
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'kz', N'«{projectId}» жобасының кейбір құжаттарын қайта есептеуге қою мүмкін болмады ({documents}): {documentIds}. Олар қайта есептелгенше сандары ескірген болуы мүмкін. Тапсырманы қайта іске қосыңыз; қате қайталанса, әкімшіге хабарлаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- JOBS-project-months ── end of section ──
-- JOBS-project-months ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.kind.projectMonthsRecalculation', N'en', N'Queueing project documents for recalculation', 1),
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'en', N'Some documents of the project "{projectId}" could not be queued for recalculation ({documents}): {documentIds}. Until they are recalculated, their numbers may be out of date. Start the job again; if it fails again, tell your administrator.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS-project-months ── end of section ──
