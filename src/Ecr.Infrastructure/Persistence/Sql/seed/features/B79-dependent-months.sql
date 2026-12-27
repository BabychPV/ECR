-- B79:dependent-months ── ru/kz: відмова DependentMonthsLocked — від загального стовпця залежать розрахунки затверджених місяців (B79); власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'deny.DependentMonthsLocked', N'ru', N'Это значение показывают утверждённые периоды. Верните эти периоды на редактирование, измените значение и пересчитайте.'),
    (N'deny.DependentMonthsLocked', N'kz', N'Бұл мәнді бекітілген кезеңдер көрсетеді. Сол кезеңдерді өңдеуге қайтарып, мәнді өзгертіңіз де, қайта есептеңіз.'),
    (N'myTasks.approval.recalculated', N'ru', N'Пересчитано после подачи'),
    (N'myTasks.approval.recalculated', N'kz', N'Берілгеннен кейін қайта есептелді'),
    (N'myTasks.approval.recalculatedHint', N'ru', N'Числа этого листа изменились после подачи. Проверьте их перед утверждением.'),
    (N'myTasks.approval.recalculatedHint', N'kz', N'Бұл парақтың сандары берілгеннен кейін өзгерді. Бекітер алдында тексеріңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- B79:dependent-months ── кінець секції ──

-- B79:dependent-months ── en: відмова DependentMonthsLocked; ru/kz — порцією B79:dependent-months вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'deny.DependentMonthsLocked', N'en', N'Approved periods show this value. Return those periods for editing, change the value and recalculate.', 1),
    (N'myTasks.approval.recalculated', N'en', N'Recalculated after submission', 1),
    (N'myTasks.approval.recalculatedHint', N'en', N'Numbers on this sheet changed after it was submitted. Review them before approving.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- B79:dependent-months ── кінець секції ──

-- B79:dependent-months ── the text no longer says that calculations depend on the value: an approved month also protects a
-- shared value that no calculation reads (fx-shared-value-edit-in-approved-month); existing databases get it below ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'deny.DependentMonthsLocked', N'en', N'Calculations of approved months depend on this value. Return those months for editing, change the value and recalculate.', N'Approved periods show this value. Return those periods for editing, change the value and recalculate.'),
    (N'deny.DependentMonthsLocked', N'ru', N'От этого значения зависят расчёты утверждённых месяцев. Верните эти месяцы на редактирование, измените значение и пересчитайте.', N'Это значение показывают утверждённые периоды. Верните эти периоды на редактирование, измените значение и пересчитайте.'),
    (N'deny.DependentMonthsLocked', N'kz', N'Бекітілген айлардың есептеулері осы мәнге тәуелді. Сол айларды өңдеуге қайтарып, мәнді өзгертіңіз де, қайта есептеңіз.', N'Бұл мәнді бекітілген кезеңдер көрсетеді. Сол кезеңдерді өңдеуге қайтарып, мәнді өзгертіңіз де, қайта есептеңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- B79:dependent-months ── кінець секції ──
