-- CALC:approved-month-mark -- fx-approved-month-mark: a number of an approved month that would be another one today: a warning, never a formula error.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.calcError.approved', N'en', N'The month is approved, so this number stays. {source} was changed later: calculated today, the number would be different · since {when}. If the new number is needed, reopen the sheet for edits: it is then recalculated.', 1),
    (N'grid.calcError.approvedHidden', N'en', N'The month is approved, so this number stays. A value it depends on was changed later: calculated today, the number would be different · since {when}. If the new number is needed, reopen the sheet for edits: it is then recalculated.', 1),
    (N'document.formulaErrors.approvedTitle', N'en', N'Approved numbers that would be different today', 1),
    (N'document.formulaErrors.approvedSummary', N'en', N'Cells: {count} · the approved numbers stay', 1),
    (N'document.formulaErrors.approvedBy', N'en', N'the approved number stays, {source} was changed later', 1),
    (N'document.formulaErrors.approvedHidden', N'en', N'the approved number stays, a value it depends on was changed later', 1),
    (N'document.calcIssues.approvedNumber.title', N'en', N'Approved numbers that would be different today', 1),
    (N'inspector.issues.calc.approvedNumber.problem', N'en', N'Approved numbers that would be different today', 1),
    (N'inspector.issues.calc.approvedNumber.why', N'en', N'A value they depend on was changed after the month was approved. The approved numbers stay. If the new ones are needed, reopen the sheet for edits: it is then recalculated.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.calcError.approved', N'ru', N'Месяц утверждён, поэтому число остаётся. {source} изменено позже: при расчёте сегодня число было бы другим · с {when}. Если нужно новое число, переоткройте лист для правок — он будет пересчитан.'),
    (N'grid.calcError.approved', N'kz', N'Ай бекітілген, сондықтан сан сақталады. {source} кейін өзгертілді: бүгін есептелсе, сан басқа болар еді · {when} бастап. Жаңа сан қажет болса, парақты түзету үшін қайта ашыңыз — ол қайта есептеледі.'),
    (N'grid.calcError.approvedHidden', N'ru', N'Месяц утверждён, поэтому число остаётся. Значение, от которого оно зависит, изменено позже: при расчёте сегодня число было бы другим · с {when}. Если нужно новое число, переоткройте лист для правок — он будет пересчитан.'),
    (N'grid.calcError.approvedHidden', N'kz', N'Ай бекітілген, сондықтан сан сақталады. Ол тәуелді мән кейін өзгертілді: бүгін есептелсе, сан басқа болар еді · {when} бастап. Жаңа сан қажет болса, парақты түзету үшін қайта ашыңыз — ол қайта есептеледі.'),
    (N'document.formulaErrors.approvedTitle', N'ru', N'Утверждённые числа, которые сегодня были бы другими'),
    (N'document.formulaErrors.approvedTitle', N'kz', N'Бүгін басқаша болатын бекітілген сандар'),
    (N'document.formulaErrors.approvedSummary', N'ru', N'Ячеек: {count} · утверждённые числа остаются'),
    (N'document.formulaErrors.approvedSummary', N'kz', N'Ұяшықтар: {count} · бекітілген сандар сақталады'),
    (N'document.formulaErrors.approvedBy', N'ru', N'утверждённое число остаётся, {source} изменено позже'),
    (N'document.formulaErrors.approvedBy', N'kz', N'бекітілген сан сақталады, {source} кейін өзгертілді'),
    (N'document.formulaErrors.approvedHidden', N'ru', N'утверждённое число остаётся, значение, от которого оно зависит, изменено позже'),
    (N'document.formulaErrors.approvedHidden', N'kz', N'бекітілген сан сақталады, ол тәуелді мән кейін өзгертілді'),
    (N'document.calcIssues.approvedNumber.title', N'ru', N'Утверждённые числа, которые сегодня были бы другими'),
    (N'document.calcIssues.approvedNumber.title', N'kz', N'Бүгін басқаша болатын бекітілген сандар'),
    (N'inspector.issues.calc.approvedNumber.problem', N'ru', N'Утверждённые числа, которые сегодня были бы другими'),
    (N'inspector.issues.calc.approvedNumber.problem', N'kz', N'Бүгін басқаша болатын бекітілген сандар'),
    (N'inspector.issues.calc.approvedNumber.why', N'ru', N'Значение, от которого они зависят, изменено после утверждения месяца. Утверждённые числа остаются. Если нужны новые, переоткройте лист для правок — он будет пересчитан.'),
    (N'inspector.issues.calc.approvedNumber.why', N'kz', N'Олар тәуелді мән ай бекітілгеннен кейін өзгертілді. Бекітілген сандар сақталады. Жаңалары қажет болса, парақты түзету үшін қайта ашыңыз — ол қайта есептеледі.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
