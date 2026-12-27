-- JOBS-names-project-months ── changed texts ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'en', N'Documents of project {projectId} could not be queued for recalculation (count: {documents}). Start the job again; the server log has the document numbers.', N'Some documents of the project "{projectId}" could not be queued for recalculation ({documents}): {documentIds}. Until they are recalculated, their numbers may be out of date. Start the job again; if it fails again, tell your administrator.'),
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'ru', N'Не удалось поставить на пересчёт документы проекта {projectId} (количество: {documents}). Запустите задачу ещё раз; номера документов — в журнале сервера.', N'Не удалось поставить на пересчёт часть документов проекта «{projectId}» ({documents}): {documentIds}. Пока они не пересчитаны, их числа могут быть устаревшими. Запустите задачу ещё раз; если ошибка повторится, сообщите администратору.'),
    (N'err.ECR-JOB-0409.projectMonthsNotQueued', N'kz', N'{projectId} жобасының құжаттарын қайта есептеуге қою мүмкін болмады (саны: {documents}). Тапсырманы қайта іске қосыңыз; құжат нөмірлері сервер журналында.', N'«{projectId}» жобасының кейбір құжаттарын қайта есептеуге қою мүмкін болмады ({documents}): {documentIds}. Олар қайта есептелгенше сандары ескірген болуы мүмкін. Тапсырманы қайта іске қосыңыз; қате қайталанса, әкімшіге хабарлаңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- JOBS-names-project-months ── end of section ──
