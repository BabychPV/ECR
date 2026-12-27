-- JOBS-project-months ── ru/kz: name of the job that queues the opened or migrated months of a project ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.kind.projectMonthsRecalculation', N'ru', N'Постановка документов проекта на пересчёт'),
    (N'jobs.kind.projectMonthsRecalculation', N'kz', N'Жоба құжаттарын қайта есептеуге қою'),
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'ru', N'Не удалось поставить на пересчёт документы проекта «{projectId}» (количество: {documents}). Запустите задачу ещё раз; номера документов — в журнале сервера.'),
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'kz', N'«{projectId}» жобасының құжаттарын қайта есептеуге қою мүмкін болмады (саны: {documents}). Тапсырманы қайта іске қосыңыз; құжат нөмірлері сервер журналында.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- JOBS-project-months ── end of section ──
-- JOBS-project-months ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.kind.projectMonthsRecalculation', N'en', N'Queueing project documents for recalculation', 1),
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'en', N'Documents of project "{projectId}" could not be queued for recalculation (count: {documents}). Start the job again; the server log has the document numbers.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS-project-months ── end of section ──
