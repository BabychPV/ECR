-- WF:changes-since-submission ── fx-submitted-sheet-source-data: a submitted sheet receives source data and stays submitted; the
-- history says so and the person who approves sees what changed since the submission before the decision. ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.eventAction.SourceRefreshed', N'en', N'Source data came after the submission', 1),
    (N'workflow.sourceRefreshed.cells', N'en', N'Cells changed: {count}', 1),
    (N'workflow.sourceRefreshed.rowsRemoved', N'en', N'Rows removed: {count}', 1),
    (N'workflow.sourceRefreshed.permitCells', N'en', N'Refreshed from the permit, cells changed: {count}', 1),
    (N'workflow.changesSinceSubmission', N'en', N'Changed since the submission: cells {cells}, rows added {added}, rows removed {removed}', 1),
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
    (N'workflow.sourceRefreshed.rowsRemoved', N'ru', N'Удалено строк: {count}'),
    (N'workflow.sourceRefreshed.rowsRemoved', N'kz', N'Жойылған жолдар: {count}'),
    (N'workflow.sourceRefreshed.permitCells', N'ru', N'Обновлено из разрешения, изменено ячеек: {count}'),
    (N'workflow.sourceRefreshed.permitCells', N'kz', N'Рұқсаттан жаңартылды, өзгерген ұяшықтар: {count}'),
    (N'workflow.changesSinceSubmission', N'ru', N'Изменилось после подачи: ячеек {cells}, добавлено строк {added}, удалено строк {removed}'),
    (N'workflow.changesSinceSubmission', N'kz', N'Жіберілгеннен кейін өзгерді: ұяшықтар {cells}, қосылған жолдар {added}, жойылған жолдар {removed}'),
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
