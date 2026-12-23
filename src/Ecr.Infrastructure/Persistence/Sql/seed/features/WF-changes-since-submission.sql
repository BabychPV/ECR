-- WF:changes-since-submission ── fx-submitted-sheet-source-data: a submitted sheet receives source data and stays submitted; the
-- history says so and the person who approves sees what changed since the submission before the decision. ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.eventAction.SourceRefreshed', N'en', N'Source data came after the submission', 1),
    (N'workflow.sourceRefreshed.cells', N'en', N'Cells changed: {count}', 1),
    (N'workflow.sourceRefreshed.permitCells', N'en', N'Refreshed from the permit, cells changed: {count}', 1),
    (N'workflow.sourceRefreshed.results', N'en', N'Calculated results changed: {count}', 1),
    (N'workflow.sourceRefreshed.rowsWaitToAdd', N'en', N'New rows of the source: {count}. They are added when the sheet is returned to work.', 1),
    (N'workflow.sourceRefreshed.rowsWaitToRemove', N'en', N'Rows the source has no more: {count}. They are removed when the sheet is returned to work.', 1),
    (N'workflow.changesSinceSubmission', N'en', N'Cells changed since the submission: {cells}', 1),
    (N'workflow.changesSinceSubmissionAtLeast', N'en', N'Cells changed since the submission: at least {cells}. Only the newest changes are counted; load more to see the rest.', 1),
    (N'workflow.resultsSinceSubmission', N'en', N'Calculated results changed since the submission: {count}. They are not in the list; look at them in the sheet.', 1),
    (N'workflow.rowsWaitForReturn', N'en', N'The rows of the source are not the same any more: new {added}, gone {removed}. The sheet keeps its rows; they are updated when it is returned to work.', 1),
    (N'workflow.changesSinceSubmissionList', N'en', N'What changed since the submission', 1),
    (N'workflow.noChangesSinceSubmission', N'en', N'No number has changed since the submission.', 1),
    (N'workflow.changedSinceSeen', N'en', N'Not approved: new changes since you opened this: {count}. The list is up to date now. Look at it again and approve.', 1),
    (N'audit.source', N'en', N'Source', 1),
    (N'err.ECR-DOC-0409.changedSinceSeen', N'en', N'New changes in the sheet since you opened it: {count}. The approval was not recorded. Open the list of changes again and repeat the decision.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ⚠ kz: a working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.eventAction.SourceRefreshed', N'ru', N'После подачи пришли данные источника'),
    (N'workflow.eventAction.SourceRefreshed', N'kz', N'Жіберілгеннен кейін дереккөз деректері келді'),
    (N'workflow.sourceRefreshed.cells', N'ru', N'Изменено ячеек: {count}'),
    (N'workflow.sourceRefreshed.cells', N'kz', N'Өзгерген ұяшықтар: {count}'),
    (N'workflow.sourceRefreshed.permitCells', N'ru', N'Обновлено из разрешения, изменено ячеек: {count}'),
    (N'workflow.sourceRefreshed.permitCells', N'kz', N'Рұқсаттан жаңартылды, өзгерген ұяшықтар: {count}'),
    (N'workflow.sourceRefreshed.results', N'ru', N'Изменено рассчитанных результатов: {count}'),
    (N'workflow.sourceRefreshed.results', N'kz', N'Өзгерген есептеу нәтижелері: {count}'),
    (N'workflow.sourceRefreshed.rowsWaitToAdd', N'ru', N'Новых строк в источнике: {count}. Они добавятся, когда лист вернут в работу.'),
    (N'workflow.sourceRefreshed.rowsWaitToAdd', N'kz', N'Дереккөздегі жаңа жолдар: {count}. Олар парақ жұмысқа қайтарылғанда қосылады.'),
    (N'workflow.sourceRefreshed.rowsWaitToRemove', N'ru', N'Строк, которых в источнике больше нет: {count}. Они удалятся, когда лист вернут в работу.'),
    (N'workflow.sourceRefreshed.rowsWaitToRemove', N'kz', N'Дереккөзде енді жоқ жолдар: {count}. Олар парақ жұмысқа қайтарылғанда жойылады.'),
    (N'workflow.changesSinceSubmission', N'ru', N'Изменено ячеек после подачи: {cells}'),
    (N'workflow.changesSinceSubmission', N'kz', N'Жіберілгеннен кейін өзгерген ұяшықтар: {cells}'),
    (N'workflow.changesSinceSubmissionAtLeast', N'ru', N'Изменено ячеек после подачи: не менее {cells}. Посчитаны только последние изменения; загрузите ещё, чтобы увидеть остальные.'),
    (N'workflow.changesSinceSubmissionAtLeast', N'kz', N'Жіберілгеннен кейін өзгерген ұяшықтар: кемінде {cells}. Тек соңғы өзгерістер саналды; қалғанын көру үшін тағы жүктеңіз.'),
    (N'workflow.resultsSinceSubmission', N'ru', N'Изменено рассчитанных результатов после подачи: {count}. В списке их нет; посмотрите их на листе.'),
    (N'workflow.resultsSinceSubmission', N'kz', N'Жіберілгеннен кейін өзгерген есептеу нәтижелері: {count}. Олар тізімде жоқ; оларды парақтан қараңыз.'),
    (N'workflow.rowsWaitForReturn', N'ru', N'Строки источника уже другие: новых {added}, исчезло {removed}. Лист сохраняет свои строки; они обновятся, когда его вернут в работу.'),
    (N'workflow.rowsWaitForReturn', N'kz', N'Дереккөз жолдары енді басқа: жаңа {added}, жойылған {removed}. Парақ өз жолдарын сақтайды; олар парақ жұмысқа қайтарылғанда жаңарады.'),
    (N'workflow.changesSinceSubmissionList', N'ru', N'Что изменилось после подачи'),
    (N'workflow.changesSinceSubmissionList', N'kz', N'Жіберілгеннен кейін не өзгерді'),
    (N'workflow.noChangesSinceSubmission', N'ru', N'После подачи ни одно число не изменилось.'),
    (N'workflow.noChangesSinceSubmission', N'kz', N'Жіберілгеннен кейін бірде-бір сан өзгерген жоқ.'),
    (N'workflow.changedSinceSeen', N'ru', N'Не утверждено: новых изменений с момента открытия: {count}. Список уже обновлён. Просмотрите его ещё раз и утвердите.'),
    (N'workflow.changedSinceSeen', N'kz', N'Бекітілмеді: ашылғаннан бергі жаңа өзгерістер: {count}. Тізім жаңартылды. Оны қайта қарап, бекітіңіз.'),
    (N'audit.source', N'ru', N'Источник'),
    (N'audit.source', N'kz', N'Дереккөз'),
    (N'err.ECR-DOC-0409.changedSinceSeen', N'ru', N'Новых изменений на листе с момента открытия: {count}. Утверждение не записано. Откройте список изменений ещё раз и повторите решение.'),
    (N'err.ECR-DOC-0409.changedSinceSeen', N'kz', N'Парақ ашылғаннан бергі жаңа өзгерістер: {count}. Бекіту жазылмады. Өзгерістер тізімін қайта ашып, шешімді қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
