-- WF:source-changed-cells ── fx-source-changed-cells-in-grid: on a submitted sheet the table frames the cells whose value isn't the
-- submitted one any more, and says what was submitted. ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.sinceSubmission.count', N'en', N'Changed since the submission: {count}. These cells have a frame.', 1),
    (N'grid.sinceSubmission.atLeast', N'en', N'Changed since the submission: at least {count}. Only the newest changes have a frame; the approval window lists all of them.', 1),
    (N'grid.sinceSubmission.resultsNotCompared', N'en', N'Calculated again after the submission: {count} results. Their submitted numbers aren''t kept, so they have no frame. To compare them from now on, return the sheet and submit it again.', 1),
    (N'grid.sinceSubmission.next', N'en', N'Next changed cell', 1),
    (N'grid.sinceSubmission.hint', N'en', N'Changed since the submission by a calculation. Submitted: {value}.', 1),
    (N'grid.sinceSubmission.hintSource', N'en', N'Changed since the submission by the source {source}. Submitted: {value}.', 1),
    (N'grid.sinceSubmission.submitted', N'en', N'Submitted: {value}', 1),
    (N'grid.sinceSubmission.empty', N'en', N'empty', 1),
    (N'grid.legend.sinceSubmission', N'en', N'The value isn''t the submitted one any more: new source data or a calculation. Hover over the cell or select it to see the submitted value.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ⚠ kz: a working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.sinceSubmission.count', N'ru', N'Изменено после подачи: {count}. Эти ячейки обведены рамкой.'),
    (N'grid.sinceSubmission.count', N'kz', N'Жіберілгеннен кейін өзгерді: {count}. Бұл ұяшықтар жақтаумен қоршалған.'),
    (N'grid.sinceSubmission.atLeast', N'ru', N'Изменено после подачи: не менее {count}. Рамкой обведены только последние изменения; все они перечислены в окне утверждения.'),
    (N'grid.sinceSubmission.atLeast', N'kz', N'Жіберілгеннен кейін өзгерді: кемінде {count}. Тек соңғы өзгерістер жақтаумен қоршалған; барлығы бекіту терезесінде көрсетілген.'),
    (N'grid.sinceSubmission.resultsNotCompared', N'ru', N'Рассчитано заново после подачи: {count} результатов. Их поданные числа не сохранены, поэтому рамки нет. Чтобы сравнивать их дальше, верните лист и подайте его снова.'),
    (N'grid.sinceSubmission.resultsNotCompared', N'kz', N'Жіберілгеннен кейін қайта есептелді: {count} нәтиже. Олардың жіберілген сандары сақталмаған, сондықтан жақтау жоқ. Бұдан әрі салыстыру үшін парақты қайтарып, қайта жіберіңіз.'),
    (N'grid.sinceSubmission.next', N'ru', N'Следующая изменённая ячейка'),
    (N'grid.sinceSubmission.next', N'kz', N'Келесі өзгерген ұяшық'),
    (N'grid.sinceSubmission.hint', N'ru', N'Изменено расчётом после подачи. Было подано: {value}.'),
    (N'grid.sinceSubmission.hint', N'kz', N'Жіберілгеннен кейін есептеумен өзгертілді. Жіберілген мән: {value}.'),
    (N'grid.sinceSubmission.hintSource', N'ru', N'Изменено после подачи источником {source}. Было подано: {value}.'),
    (N'grid.sinceSubmission.hintSource', N'kz', N'Жіберілгеннен кейін {source} дереккөзі өзгертті. Жіберілген мән: {value}.'),
    (N'grid.sinceSubmission.submitted', N'ru', N'Подано: {value}'),
    (N'grid.sinceSubmission.submitted', N'kz', N'Жіберілген: {value}'),
    (N'grid.sinceSubmission.empty', N'ru', N'пусто'),
    (N'grid.sinceSubmission.empty', N'kz', N'бос'),
    (N'grid.legend.sinceSubmission', N'ru', N'Значение уже не то, что было подано: новые данные источника или расчёт. Наведите указатель на ячейку или выберите её, чтобы увидеть поданное значение.'),
    (N'grid.legend.sinceSubmission', N'kz', N'Мән енді жіберілгендей емес: дереккөздің жаңа деректері немесе есептеу. Жіберілген мәнді көру үшін ұяшықты меңзеңіз немесе таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
