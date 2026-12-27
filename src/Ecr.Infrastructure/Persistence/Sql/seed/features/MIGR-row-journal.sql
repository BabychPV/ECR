-- MIGR:row-journal -- ru/kz: sheet log entries of rows changed by a template version migration --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.VersionMigration', N'ru', N'Перенос на новую версию шаблона'),
    (N'audit.originLabel.VersionMigration', N'kz', N'Үлгінің жаңа нұсқасына көшіру'),
    (N'inspector.rowRestored', N'ru', N'Строка восстановлена'),
    (N'inspector.resultsOutOfDateHint', N'ru', N'Проект перешёл на другую версию шаблона после последнего расчёта этого листа. Система пересчитывает период сама. Если отметка остаётся, пересчитайте период кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateHint', N'kz', N'Осы парақтың соңғы есебінен кейін жоба үлгінің басқа нұсқасына көшті. Жүйе кезеңді өзі қайта есептейді. Белгі қалып қойса, кезеңді «Қайта есептеу» батырмасымен қайта есептеңіз.'),
    (N'inspector.rowRestored', N'kz', N'Жол қалпына келтірілді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- MIGR:row-journal -- end of section --

-- MIGR:row-journal -- en; ru/kz above --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.VersionMigration', N'en', N'Template version migration', 1),
    (N'inspector.rowRestored', N'en', N'Row restored', 1),
    (N'inspector.resultsOutOfDateHint', N'en', N'The project moved to another template version after the last calculation of this sheet. The system recalculates the period by itself. If the mark stays, recalculate the period with the Recalculate button.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- MIGR:row-journal -- end of section --

-- MIGR:row-journal -- changed texts: a queued recalculation is not only an edit, results are out of date also after a version change --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-SUB-4221.ownRecalculationPending', N'en',
     N'The sheet cannot be submitted or approved: this document is being recalculated — try again in a minute.',
     N'The sheet cannot be submitted or approved yet: the recalculation of this document is queued or running. The usual reasons are an edit, the Recalculate button or a change of the project: its window, state or template version. It ends by itself; then submit or approve again.'),
    (N'err.ECR-SUB-4221.ownRecalculationPending', N'ru',
     N'Лист нельзя подать или утвердить: идёт пересчёт этого документа — попробуйте через минуту.',
     N'Лист пока нельзя подать или утвердить: пересчёт этого документа стоит в очереди или уже идёт. Обычные причины — правка, кнопка «Пересчитать» или изменение проекта: его окна, состояния или версии шаблона. Пересчёт завершится сам, после этого подайте или утвердите лист снова.'),
    (N'err.ECR-SUB-4221.ownRecalculationPending', N'kz',
     N'Парақты тапсыруға немесе бекітуге болмайды: осы құжат қайта есептеліп жатыр — бір минуттан соң қайталап көріңіз.',
     N'Парақты әзірге тапсыруға немесе бекітуге болмайды: осы құжатты қайта есептеу кезекте тұр немесе жүріп жатыр. Әдеттегі себептері — түзету, «Қайта есептеу» батырмасы немесе жобаның өзгеруі: терезесі, күйі немесе үлгі нұсқасы. Қайта есептеу өзі аяқталады, содан кейін парақты қайта тапсырыңыз немесе бекітіңіз.'),
    (N'err.ECR-SUB-4221.staleMethodologyResults', N'en',
     N'The sheet cannot be submitted: methodology results are stale — document inputs changed after the calculation run. Recalculate before submitting.',
     N'The sheet cannot be submitted: its results are out of date — the inputs of the document or its template version changed after the calculation run. Period to recalculate: {month}. Press Recalculate, wait until it ends, then submit again. If you have no right to recalculate, ask someone who may view the whole project to press Recalculate.'),
    (N'err.ECR-SUB-4221.staleMethodologyResults', N'ru',
     N'Лист нельзя подать: результаты методики устарели — входные данные документа изменились после запуска расчёта. Выполните пересчёт перед подачей.',
     N'Лист нельзя подать: результаты устарели — входные данные документа или версия его шаблона изменились после запуска расчёта. Период для пересчёта: {month}. Нажмите «Пересчитать», дождитесь окончания и подайте лист снова. Если у вас нет права на пересчёт, попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать».'),
    (N'err.ECR-SUB-4221.staleMethodologyResults', N'kz',
     N'Парақты тапсыруға болмайды: әдістеме нәтижелері ескірген — құжаттың кіріс мәндері есептеу іске қосылғаннан кейін өзгерді. Тапсыру алдында қайта есептеңіз.',
     N'Парақты тапсыруға болмайды: нәтижелер ескірген — құжаттың кіріс мәндері немесе үлгісінің нұсқасы есептеу іске қосылғаннан кейін өзгерді. Қайта есептелетін кезең: {month}. «Қайта есептеу» батырмасын басып, аяқталуын күтіңіз де, парақты қайта тапсырыңыз. Қайта есептеу құқығыңыз болмаса, бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз.'),
    (N'document.staleResults.hint', N'en',
     N'Input data was changed after the last calculation. Recalculate to refresh the results.',
     N'Input data, calculation settings or the template version were changed after the last calculation. Recalculate to refresh the results.'),
    (N'document.staleResults.hint', N'ru',
     N'Входные данные изменены после последнего расчёта. Пересчитайте, чтобы обновить результаты.',
     N'Входные данные, настройки расчёта или версия шаблона изменены после последнего расчёта. Пересчитайте, чтобы обновить результаты.'),
    (N'document.staleResults.hint', N'kz',
     N'Кіріс деректер соңғы есептеуден кейін өзгерген. Нәтижелерді жаңарту үшін қайта есептеңіз.',
     N'Кіріс деректер, есептеу баптаулары немесе үлгі нұсқасы соңғы есептеуден кейін өзгерген. Нәтижелерді жаңарту үшін қайта есептеңіз.'),
    (N'document.staleResults.hintSince', N'en',
     N'Input data was changed on {date}, after the last calculation. Recalculate to refresh the results.',
     N'Input data, calculation settings or the template version were changed on {date}, after the last calculation. Recalculate to refresh the results.'),
    (N'document.staleResults.hintSince', N'ru',
     N'Входные данные изменены {date}, после последнего расчёта. Пересчитайте, чтобы обновить результаты.',
     N'Входные данные, настройки расчёта или версия шаблона изменены {date}, после последнего расчёта. Пересчитайте, чтобы обновить результаты.'),
    (N'document.staleResults.hintSince', N'kz',
     N'Кіріс деректер {date} күні, соңғы есептеуден кейін өзгерген. Нәтижелерді жаңарту үшін қайта есептеңіз.',
     N'Кіріс деректер, есептеу баптаулары немесе үлгі нұсқасы {date} күні, соңғы есептеуден кейін өзгерген. Нәтижелерді жаңарту үшін қайта есептеңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- MIGR:row-journal -- end of section --
