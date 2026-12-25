-- CALC:year-number-mark -- fx-shared-number-of-approved-months: a number all months share stays while one of them is approved; what, why and what to do.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.calcError.yearNumber', N'en', N'All months share this number, and some of them are approved, so it stays. Calculated today, it would be different · since {when}. To renew it, return all approved months of this sheet to draft; that needs the right to return documents.', 1),
    (N'document.formulaErrors.yearNumber', N'en', N'all months share this number and some of them are approved, so it stays', 1),
    (N'document.calcIssues.yearNumber.title', N'en', N'Numbers shared by all months that would be different today', 1),
    (N'inspector.issues.calc.yearNumber.problem', N'en', N'Numbers shared by all months that would be different today', 1),
    (N'inspector.issues.calc.yearNumber.why', N'en', N'Every month of the year shows these numbers, and some of the months are approved, so the numbers stay. To renew them, return all approved months of the sheet to draft; that needs the right to return documents, and a closed period has to be opened first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.calcError.yearNumber', N'ru', N'Это число общее для всех месяцев, и некоторые из них утверждены, поэтому оно остаётся. При расчёте сегодня оно было бы другим · с {when}. Чтобы обновить его, верните в черновик все утверждённые месяцы этого листа; для этого нужно право возвращать документы.'),
    (N'grid.calcError.yearNumber', N'kz', N'Бұл сан барлық айларға ортақ, ал олардың кейбірі бекітілген, сондықтан ол сақталады. Бүгін есептелсе, ол басқа болар еді · {when} бастап. Оны жаңарту үшін осы парақтың барлық бекітілген айларын нобайға қайтарыңыз; ол үшін құжаттарды қайтару құқығы керек.'),
    (N'document.formulaErrors.yearNumber', N'ru', N'число общее для всех месяцев, и некоторые из них утверждены, поэтому оно остаётся'),
    (N'document.formulaErrors.yearNumber', N'kz', N'сан барлық айларға ортақ, ал олардың кейбірі бекітілген, сондықтан ол сақталады'),
    (N'document.calcIssues.yearNumber.title', N'ru', N'Общие для всех месяцев числа, которые сегодня были бы другими'),
    (N'document.calcIssues.yearNumber.title', N'kz', N'Бүгін басқаша болатын, барлық айларға ортақ сандар'),
    (N'inspector.issues.calc.yearNumber.problem', N'ru', N'Общие для всех месяцев числа, которые сегодня были бы другими'),
    (N'inspector.issues.calc.yearNumber.problem', N'kz', N'Бүгін басқаша болатын, барлық айларға ортақ сандар'),
    (N'inspector.issues.calc.yearNumber.why', N'ru', N'Эти числа показывает каждый месяц года, и некоторые месяцы утверждены, поэтому числа остаются. Чтобы обновить их, верните в черновик все утверждённые месяцы листа; для этого нужно право возвращать документы, а закрытый период сначала нужно открыть.'),
    (N'inspector.issues.calc.yearNumber.why', N'kz', N'Бұл сандарды жылдың әр айы көрсетеді, ал кейбір айлар бекітілген, сондықтан сандар сақталады. Оларды жаңарту үшін парақтың барлық бекітілген айларын нобайға қайтарыңыз; ол үшін құжаттарды қайтару құқығы керек, ал жабық кезеңді алдымен ашу керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
