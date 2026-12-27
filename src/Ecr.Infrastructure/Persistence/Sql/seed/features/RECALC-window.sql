-- RECALC:window ── ru/kz: перерахунок у межах вікна проєкту (рішення людини 12.12, план «вікно проєкту» §6): місяць, закритий для
-- вводу, перераховується, доки відкрите вікно проєкту; відмова — лише поза вікном; чернетка, перерахована після закриття вводу,
-- отримує видиму позначку.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-4221.windowClosed', N'ru', N'Окно проекта закончилось: период {period} больше не пересчитывается. Продлите окно проекта или откройте период повторно (с причиной), затем запустите пересчёт.'),
    (N'err.ECR-CALC-4221.windowClosed', N'kz', N'Жоба терезесі аяқталды: {period} кезеңі енді қайта есептелмейді. Жоба терезесін ұзартыңыз немесе кезеңді қайта ашыңыз (себебін көрсетіп), содан кейін қайта есептеуді іске қосыңыз.'),
    (N'sheet.recalculatedAfterInputClosed', N'ru', N'Пересчитано после закрытия ввода'),
    (N'sheet.recalculatedAfterInputClosed', N'kz', N'Енгізу жабылғаннан кейін қайта есептелді'),
    (N'sheet.recalculatedAfterInputClosedHint', N'ru', N'числа этого листа изменились при пересчёте уже после закрытия ввода за период. Проверьте их.'),
    (N'sheet.recalculatedAfterInputClosedHint', N'kz', N'бұл парақтың сандары кезең бойынша енгізу жабылғаннан кейін қайта есептеу кезінде өзгерді. Оларды тексеріңіз.'),
    (N'calcStatus.windowClosedMonths', N'ru', N'{months}: окно проекта закончилось — не пересчитываются'),
    (N'calcStatus.windowClosedMonths', N'kz', N'{months}: жоба терезесі аяқталды — қайта есептелмейді'),
    (N'calcStatus.recalculatedAfterInputClosed', N'ru', N'Этот лист пересчитан после закрытия ввода за период'),
    (N'calcStatus.recalculatedAfterInputClosed', N'kz', N'Бұл парақ кезең бойынша енгізу жабылғаннан кейін қайта есептелді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RECALC:window ── кінець секції ──
-- RECALC:window ── перерахунок у межах вікна проєкту (en); ru/kz — порцією RECALC:window вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-4221.windowClosed', N'en', N'The project window has ended: period {period} is no longer recalculated. Extend the project window or reopen the period (with a reason), then run the recalculation.', 1),
    (N'sheet.recalculatedAfterInputClosed', N'en', N'Recalculated after input closed', 1),
    (N'sheet.recalculatedAfterInputClosedHint', N'en', N'numbers on this sheet changed in a recalculation after input for the period was closed. Review them.', 1),
    (N'calcStatus.windowClosedMonths', N'en', N'{months}: project window ended — not recalculated', 1),
    (N'calcStatus.recalculatedAfterInputClosed', N'en', N'This sheet was recalculated after input for the period was closed', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RECALC:window ── кінець секції ──

-- RECALC:window ── змінений текст наявного ключа (нове значення стоїть і в джерелі MERGE, B80-source-impact.sql): діалог «що буде
-- перераховано» називає закритий період пропущеним лише ПОЗА вікном проєкту — у вікні він перераховується (рішення людини 12.12) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'sourceImpact.status.closed', N'en',
     N'will NOT be recalculated — the period is closed; approved data in it becomes stale',
     N'will NOT be recalculated — the period is closed and the project window has ended (or the project is archived); data in it becomes stale'),
    (N'sourceImpact.status.closed', N'ru',
     N'НЕ будет пересчитан — период закрыт; утверждённые данные в нём устареют',
     N'НЕ будет пересчитан — период закрыт, а окно проекта закончилось (или проект в архиве); данные в нём устареют'),
    (N'sourceImpact.status.closed', N'kz',
     N'қайта есептелмейді — кезең жабық; ондағы бекітілген деректер ескіреді',
     N'қайта есептелмейді — кезең жабық, ал жоба терезесі аяқталды (немесе жоба мұрағатта); ондағы деректер ескіреді')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- RECALC:window ── кінець секції ──

-- RECALC:window ── прибрані ключі (рішення людини 12.12, план §1.2): «закриті — не перераховуються» замінено на
-- calcStatus.windowClosedMonths; причини «закритий якір року — лише річні значення» (B24) більше немає ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'calcStatus.lockedMonths', N'en', N'{months}: closed — not recalculated'),
    (N'calcStatus.lockedMonths', N'ru', N'{months}: закрыты — не пересчитываются'),
    (N'calcStatus.lockedMonths', N'kz', N'{months}: жабық — қайта есептелмейді'),
    (N'sourceImpact.why.annualAnchor', N'en', N'closed first month of the year: only annual values are recalculated'),
    (N'sourceImpact.why.annualAnchor', N'ru', N'закрытый первый месяц года: пересчитываются только годовые значения'),
    (N'sourceImpact.why.annualAnchor', N'kz', N'жылдың жабық бірінші айы: тек жылдық мәндер қайта есептеледі')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- RECALC:window ── кінець секції ──
