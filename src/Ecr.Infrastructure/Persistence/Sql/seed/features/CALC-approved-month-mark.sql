-- CALC:approved-month-mark -- fx-approved-month-mark: a number of an approved month that would be another one today: a warning, never a formula error.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'calcStatus.approvedMonthsHint', N'en', N'Data that the calculations of these months can read was changed after the approval. The approved figures stay. The new ones come when the sheet is reopened for edits and recalculated; someone who approves the sheet can reopen it.', 1),
    (N'grid.calcError.approved', N'en', N'This number was approved, so it stays. {source} was changed later: calculated today, the number would be different · since {when}. The new number comes when the sheet is reopened for edits and recalculated; someone who approves the sheet can reopen it.', 1),
    (N'grid.calcError.approvedHidden', N'en', N'This number was approved, so it stays. A value it depends on was changed later: calculated today, the number would be different · since {when}. The new number comes when the sheet is reopened for edits and recalculated; someone who approves the sheet can reopen it.', 1),
    (N'document.formulaErrors.approvedTitle', N'en', N'Approved numbers that would be different today', 1),
    (N'document.formulaErrors.approvedSummary', N'en', N'Cells: {count} · the approved numbers stay', 1),
    (N'document.formulaErrors.approvedBy', N'en', N'the approved number stays, {source} was changed later', 1),
    (N'document.formulaErrors.approvedHidden', N'en', N'the approved number stays, a value it depends on was changed later', 1),
    (N'document.calcIssues.approvedNumber.title', N'en', N'Approved numbers that would be different today', 1),
    (N'inspector.issues.calc.approvedNumber.problem', N'en', N'Approved numbers that would be different today', 1),
    (N'inspector.issues.calc.approvedNumber.why', N'en', N'A value they depend on was changed after the month was approved. The approved numbers stay. The new ones come when the sheet is reopened for edits and recalculated; someone who approves the sheet can reopen it.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'calcStatus.approvedMonthsHint', N'ru', N'Данные, которые могут читать расчёты этих месяцев, изменены после утверждения. Утверждённые показатели остаются. Новые появятся, когда лист переоткроют для правок и пересчитают; переоткрыть его может тот, кто его утверждает.'),
    (N'calcStatus.approvedMonthsHint', N'kz', N'Осы айлардың есептеулері оқи алатын деректер бекітілгеннен кейін өзгертілді. Бекітілген көрсеткіштер сақталады. Жаңалары парақ түзету үшін қайта ашылып, қайта есептелгенде шығады; парақты оны бекітетін адам қайта аша алады.'),
    (N'grid.calcError.approved', N'ru', N'Это число утверждено, поэтому оно остаётся. {source} изменено позже: при расчёте сегодня число было бы другим · с {when}. Новое число появится, когда лист переоткроют для правок и пересчитают; переоткрыть его может тот, кто его утверждает.'),
    (N'grid.calcError.approved', N'kz', N'Бұл сан бекітілген, сондықтан ол сақталады. {source} кейін өзгертілді: бүгін есептелсе, сан басқа болар еді · {when} бастап. Жаңа сан парақ түзету үшін қайта ашылып, қайта есептелгенде шығады; парақты оны бекітетін адам қайта аша алады.'),
    (N'grid.calcError.approvedHidden', N'ru', N'Это число утверждено, поэтому оно остаётся. Значение, от которого оно зависит, изменено позже: при расчёте сегодня число было бы другим · с {when}. Новое число появится, когда лист переоткроют для правок и пересчитают; переоткрыть его может тот, кто его утверждает.'),
    (N'grid.calcError.approvedHidden', N'kz', N'Бұл сан бекітілген, сондықтан ол сақталады. Ол тәуелді мән кейін өзгертілді: бүгін есептелсе, сан басқа болар еді · {when} бастап. Жаңа сан парақ түзету үшін қайта ашылып, қайта есептелгенде шығады; парақты оны бекітетін адам қайта аша алады.'),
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
    (N'inspector.issues.calc.approvedNumber.why', N'ru', N'Значение, от которого они зависят, изменено после утверждения месяца. Утверждённые числа остаются. Новые появятся, когда лист переоткроют для правок и пересчитают; переоткрыть его может тот, кто его утверждает.'),
    (N'inspector.issues.calc.approvedNumber.why', N'kz', N'Олар тәуелді мән ай бекітілгеннен кейін өзгертілді. Бекітілген сандар сақталады. Жаңалары парақ түзету үшін қайта ашылып, қайта есептелгенде шығады; парақты оны бекітетін адам қайта аша алады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'calcStatus.approvedMonths', N'en', N'{months}: approved — figures are never recalculated', N'{months}: approved figures kept, their data was changed later'),
    (N'calcStatus.approvedMonths', N'ru', N'{months}: утверждены — показатели не пересчитываются', N'{months}: утверждённые показатели сохранены, их данные изменены позже'),
    (N'calcStatus.approvedMonths', N'kz', N'{months}: бекітілген — көрсеткіштер қайта есептелмейді', N'{months}: бекітілген көрсеткіштер сақталды, олардың деректері кейін өзгертілді')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
