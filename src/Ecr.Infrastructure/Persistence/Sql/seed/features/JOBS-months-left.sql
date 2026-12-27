-- JOBS-months-left ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-JOB-0409.projectMonthsLeft', N'ru', N'Не удалось поставить на пересчёт часть документов проекта «{projectId}» (количество: {documents}). Пока они не пересчитаны, их числа могут быть устаревшими. Запустите задачу ещё раз; если ошибка повторится, сообщите администратору.'),
    (N'err.ECR-JOB-0409.projectMonthsLeft', N'kz', N'«{projectId}» жобасының кейбір құжаттарын қайта есептеуге қою мүмкін болмады (саны: {documents}). Олар қайта есептелгенше сандары ескірген болуы мүмкін. Тапсырманы қайта іске қосыңыз; қате қайталанса, әкімшіге хабарлаңыз.'),
    (N'err.ECR-JOB-0409.projectMonthsDocuments', N'ru', N'Документы проекта «{projectId}», не поставленные на пересчёт: {documentIds}.'),
    (N'err.ECR-JOB-0409.projectMonthsDocuments', N'kz', N'«{projectId}» жобасының қайта есептеуге қойылмаған құжаттары: {documentIds}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- JOBS-months-left ── end of section ──
-- JOBS-months-left ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-JOB-0409.projectMonthsLeft', N'en', N'Some documents of the project "{projectId}" could not be queued for recalculation (count: {documents}). Until they are recalculated, their numbers may be out of date. Start the job again; if it fails again, tell your administrator.', 1),
    (N'err.ECR-JOB-0409.projectMonthsDocuments', N'en', N'Documents of the project "{projectId}" that were not queued for recalculation: {documentIds}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS-months-left ── end of section ──
