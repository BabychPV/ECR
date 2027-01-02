-- WF:source-changed-cells ── fx-source-changed-cells-in-grid: on a submitted sheet the table frames the cells whose value isn't the
-- submitted one any more, and says what was submitted. ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.sinceSubmission.count', N'en', N'Changed since the submission: {count}. These cells have a frame.', 1),
    (N'grid.sinceSubmission.atLeast', N'en', N'Changed since the submission: at least {count}. Only the newest changes have a frame; the approval window lists all of them.', 1),
    (N'grid.sinceSubmission.newestSame', N'en', N'There are many changes since the submission. The newest of them left the values of this sheet as submitted; older ones aren''t checked here. The approval window lists all of them.', 1),
    (N'grid.sinceSubmission.resultsNotCompared', N'en', N'Not compared with the submission: {count} {count|result|results}. Their submitted numbers aren''t known for certain: they aren''t kept any more, or a methodology binding or a value its rule uses was changed. These cells have no frame.', 1),
    (N'grid.sinceSubmission.failed', N'en', N'Changes since submission could not be loaded.', 1),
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
    (N'grid.sinceSubmission.newestSame', N'ru', N'После подачи много изменений. После последних из них значения этого листа такие, как были поданы; более ранние здесь не проверены. Все они перечислены в окне утверждения.'),
    (N'grid.sinceSubmission.newestSame', N'kz', N'Жіберілгеннен кейін өзгеріс көп. Соңғыларынан кейін осы парақтың мәндері жіберілгендей; бұрынғылары мұнда тексерілмеген. Барлығы бекіту терезесінде көрсетілген.'),
    (N'grid.sinceSubmission.resultsNotCompared', N'ru', N'Не сравнено с поданным, результатов: {count}. Их поданные числа точно не известны: они уже не хранятся, либо изменена привязка методологии или значение, которое использует её правило. Рамки у этих ячеек нет.'),
    (N'grid.sinceSubmission.resultsNotCompared', N'kz', N'Жіберілгенмен салыстырылмаған нәтижелер: {count}. Олардың жіберілген сандары нақты белгісіз: олар енді сақталмайды немесе әдістеме байланысы не оның ережесі қолданатын мән өзгертілген. Бұл ұяшықтарда жақтау жоқ.'),
    (N'grid.sinceSubmission.failed', N'ru', N'Не удалось загрузить изменения после подачи.'),
    (N'grid.sinceSubmission.failed', N'kz', N'Жіберілгеннен кейінгі өзгерістерді жүктеу мүмкін болмады.'),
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
