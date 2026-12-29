-- DOC:migrate-approved-marks -- F268: the preview of a move names the approved months that will be marked: ru/kz (kz to be checked) --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.migrateApprovedMarks', N'ru', N'После перехода эти утверждённые периоды могут получить отметку «данные изменились». Числа в них не изменятся.'),
    (N'documents.migrateApprovedMarks', N'kz', N'Ауысудан кейін бұл бекітілген кезеңдер «деректер өзгерді» белгісін алуы мүмкін. Олардағы сандар өзгермейді.'),
    (N'documents.migrateApprovedMarkItem', N'ru', N'Документ {document}, лист {sheet}: {periods}'),
    (N'documents.migrateApprovedMarkItem', N'kz', N'{document} құжаты, {sheet} парағы: {periods}'),
    (N'documents.migratePeriodRange', N'ru', N'{from} – {to}'),
    (N'documents.migratePeriodRange', N'kz', N'{from} – {to}'),
    (N'documents.migrateMoreApprovedMarks', N'ru', N'Ещё утверждённых периодов, не показанных в списке: {count}'),
    (N'documents.migrateMoreApprovedMarks', N'kz', N'Тізімде көрсетілмеген тағы бекітілген кезеңдер: {count}'),
    (N'documents.migrateWarnCalculationOwed', N'ru', N'Расчёт ещё не выполнен. Он может отметить и другие утверждённые периоды: сначала пересчитайте.'),
    (N'documents.migrateWarnCalculationOwed', N'kz', N'Есептеу әлі орындалмаған. Ол басқа бекітілген кезеңдерді да белгілеуі мүмкін: алдымен қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.migrateApprovedMarks', N'en', N'After the move these approved periods may be marked as "data has changed". The numbers in them will not change.', 1),
    (N'documents.migrateApprovedMarkItem', N'en', N'Document {document}, sheet {sheet}: {periods}', 1),
    (N'documents.migratePeriodRange', N'en', N'{from} to {to}', 1),
    (N'documents.migrateMoreApprovedMarks', N'en', N'More approved periods that the list does not show: {count}', 1),
    (N'documents.migrateWarnCalculationOwed', N'en', N'A calculation is still owed. It may mark further approved periods: calculate first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
