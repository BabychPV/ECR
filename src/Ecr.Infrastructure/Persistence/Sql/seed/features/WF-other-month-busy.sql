-- WF:other-month-busy -- fx-late-row-year-number-missing: a submission or an approval waited in vain for another month of the same sheet.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-4091.otherMonthBusyHidden', N'en', N'This sheet is being submitted, approved or changed for another month right now. This month changes a number that is shared by all months of the year, so it has to wait for that. Your step was not carried out and nothing was lost; try again in a moment. If it stays so, ask a person with access to all months of the document: they see which month it is.', 1),
    (N'err.ECR-DOC-4091.otherMonthBusy', N'en', N'This sheet is being submitted, approved or changed for {month} right now. This month changes a number that is shared by all months of the year, so it has to wait for that. Your step was not carried out and nothing was lost; try again in a moment.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-4091.otherMonthBusyHidden', N'ru', N'Этот лист прямо сейчас подаётся, утверждается или изменяется за другой месяц. Этот месяц меняет число, общее для всех месяцев года, поэтому нужно дождаться окончания. Ваше действие не выполнено, ничего не потеряно; повторите через мгновение. Если это повторяется, обратитесь к тому, у кого есть доступ ко всем месяцам документа: он видит, какой это месяц.'),
    (N'err.ECR-DOC-4091.otherMonthBusy', N'ru', N'Этот лист прямо сейчас подаётся, утверждается или изменяется за {month}. Этот месяц меняет число, общее для всех месяцев года, поэтому нужно дождаться окончания. Ваше действие не выполнено, ничего не потеряно; повторите через мгновение.'),
    (N'err.ECR-DOC-4091.otherMonthBusyHidden', N'kz', N'Бұл парақ дәл қазір басқа ай үшін тапсырылуда, бекітілуде немесе өзгертілуде. Бұл ай жылдың барлық айына ортақ санды өзгертеді, сондықтан соның аяқталуын күту керек. Әрекетіңіз орындалмады, ештеңе жоғалған жоқ; сәлден кейін қайталаңыз. Бұл қайталана берсе, құжаттың барлық айларына қолжетімділігі бар адамға хабарласыңыз: ол қай ай екенін көреді.'),
    (N'err.ECR-DOC-4091.otherMonthBusy', N'kz', N'Бұл парақ дәл қазір {month} үшін тапсырылуда, бекітілуде немесе өзгертілуде. Бұл ай жылдың барлық айына ортақ санды өзгертеді, сондықтан соның аяқталуын күту керек. Әрекетіңіз орындалмады, ештеңе жоғалған жоқ; сәлден кейін қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- WF:other-month-busy -- changed texts --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-DOC-4091.otherMonthBusyHidden', N'en',
     N'This sheet is being submitted, approved or changed for another month right now. This month changes a number that is shared by all months of the year, so it has to wait for that. Your step was not carried out and nothing was lost; try again in a moment.',
     N'This sheet is being submitted, approved or changed for another month right now. This month changes a number that is shared by all months of the year, so it has to wait for that. Your step was not carried out and nothing was lost; try again in a moment. If it stays so, ask a person with access to all months of the document: they see which month it is.'),
    (N'err.ECR-DOC-4091.otherMonthBusyHidden', N'ru',
     N'Этот лист прямо сейчас подаётся, утверждается или изменяется за другой месяц. Этот месяц меняет число, общее для всех месяцев года, поэтому нужно дождаться окончания. Ваше действие не выполнено, ничего не потеряно; повторите через мгновение.',
     N'Этот лист прямо сейчас подаётся, утверждается или изменяется за другой месяц. Этот месяц меняет число, общее для всех месяцев года, поэтому нужно дождаться окончания. Ваше действие не выполнено, ничего не потеряно; повторите через мгновение. Если это повторяется, обратитесь к тому, у кого есть доступ ко всем месяцам документа: он видит, какой это месяц.'),
    (N'err.ECR-DOC-4091.otherMonthBusyHidden', N'kz',
     N'Бұл парақ дәл қазір басқа ай үшін тапсырылуда, бекітілуде немесе өзгертілуде. Бұл ай жылдың барлық айына ортақ санды өзгертеді, сондықтан соның аяқталуын күту керек. Әрекетіңіз орындалмады, ештеңе жоғалған жоқ; сәлден кейін қайталаңыз.',
     N'Бұл парақ дәл қазір басқа ай үшін тапсырылуда, бекітілуде немесе өзгертілуде. Бұл ай жылдың барлық айына ортақ санды өзгертеді, сондықтан соның аяқталуын күту керек. Әрекетіңіз орындалмады, ештеңе жоғалған жоқ; сәлден кейін қайталаңыз. Бұл қайталана берсе, құжаттың барлық айларына қолжетімділігі бар адамға хабарласыңыз: ол қай ай екенін көреді.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- WF:other-month-busy -- end of changed texts --
