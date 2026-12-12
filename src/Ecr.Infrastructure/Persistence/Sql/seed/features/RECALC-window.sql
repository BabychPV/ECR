-- RECALC:window ── ru/kz: перерахунок у межах вікна проєкту (рішення людини 12.12, план «вікно проєкту» §6): місяць, закритий для
-- вводу, перераховується, доки відкрите вікно проєкту; відмова — лише поза вікном; чернетка, перерахована після закриття вводу,
-- отримує видиму позначку.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-4221.windowClosed', N'ru', N'Окно проекта закончилось: период {period} больше не пересчитывается. Продлите окно проекта или откройте месяц повторно (с причиной), затем запустите пересчёт.'),
    (N'err.ECR-CALC-4221.windowClosed', N'kz', N'Жоба терезесі аяқталды: {period} кезеңі енді қайта есептелмейді. Жоба терезесін ұзартыңыз немесе айды қайта ашыңыз (себебін көрсетіп), содан кейін қайта есептеуді іске қосыңыз.'),
    (N'sheet.recalculatedAfterInputClosed', N'ru', N'Пересчитано после закрытия ввода'),
    (N'sheet.recalculatedAfterInputClosed', N'kz', N'Енгізу жабылғаннан кейін қайта есептелді'),
    (N'sheet.recalculatedAfterInputClosedHint', N'ru', N'числа этого листа изменились при пересчёте уже после закрытия ввода за месяц. Проверьте их.'),
    (N'sheet.recalculatedAfterInputClosedHint', N'kz', N'бұл парақтың сандары ай бойынша енгізу жабылғаннан кейін қайта есептеу кезінде өзгерді. Оларды тексеріңіз.'),
    (N'calcStatus.windowClosedMonths', N'ru', N'{months}: окно проекта закончилось — не пересчитываются'),
    (N'calcStatus.windowClosedMonths', N'kz', N'{months}: жоба терезесі аяқталды — қайта есептелмейді'),
    (N'calcStatus.recalculatedAfterInputClosed', N'ru', N'Этот лист пересчитан после закрытия ввода за месяц'),
    (N'calcStatus.recalculatedAfterInputClosed', N'kz', N'Бұл парақ ай бойынша енгізу жабылғаннан кейін қайта есептелді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RECALC:window ── кінець секції ──
-- RECALC:window ── перерахунок у межах вікна проєкту (en); ru/kz — порцією RECALC:window вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-4221.windowClosed', N'en', N'The project window has ended: period {period} is no longer recalculated. Extend the project window or reopen the month (with a reason), then run the recalculation.', 1),
    (N'sheet.recalculatedAfterInputClosed', N'en', N'Recalculated after input closed', 1),
    (N'sheet.recalculatedAfterInputClosedHint', N'en', N'numbers on this sheet changed in a recalculation after input for the month was closed. Review them.', 1),
    (N'calcStatus.windowClosedMonths', N'en', N'{months}: project window ended — not recalculated', 1),
    (N'calcStatus.recalculatedAfterInputClosed', N'en', N'This sheet was recalculated after input for the month was closed', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RECALC:window ── кінець секції ──
