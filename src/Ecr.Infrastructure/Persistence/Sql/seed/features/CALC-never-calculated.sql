-- CALC:never-calculated ── ru/kz fx-submit-never-calculated: a month nobody calculated isn't submitted; the text says what to do and who can ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.neverCalculated', N'ru', N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот месяц, поэтому в нём нет результатов по введённым данным. Нажмите «Пересчитать», дождитесь окончания и подайте лист снова.'),
    (N'err.ECR-SUB-4221.neverCalculated', N'kz', N'Парақты тапсыруға болмайды: ол осы ай үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. «Қайта есептеу» батырмасын басып, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'ru', N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот месяц, поэтому в нём нет результатов по введённым данным. У вас нет права на пересчёт: попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать», затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'kz', N'Парақты тапсыруға болмайды: ол осы ай үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. Сізде қайта есептеу құқығы жоқ: бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'ru', N'Лист нельзя подать: он использует результаты листа «{sheetCode}», а они устарели или ещё не рассчитаны. Пересчёт этого листа не поможет: откройте лист «{sheetCode}», нажмите «Пересчитать», дождитесь окончания и подайте этот лист снова.'),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'kz', N'Парақты тапсыруға болмайды: ол «{sheetCode}» парағының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Бұл парақты қайта есептеу көмектеспейді: «{sheetCode}» парағын ашып, «Қайта есептеу» батырмасын басыңыз, аяқталуын күтіңіз де, осы парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSources', N'ru', N'Лист нельзя подать: он использует результаты других листов документа, а они устарели или ещё не рассчитаны. Пересчёт одного этого листа не поможет: выберите «Пересчитать весь документ» в меню документа, дождитесь окончания и подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSources', N'kz', N'Парақты тапсыруға болмайды: ол құжаттың басқа парақтарының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Тек осы парақты қайта есептеу көмектеспейді: құжат мәзірінен «Бүкіл құжатты қайта есептеу» әрекетін таңдап, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'ru', N'Лист нельзя подать: он использует результаты других листов документа, а они устарели или ещё не рассчитаны. Пересчёт одного этого листа не поможет: попросите коллегу, у которого в этом проекте есть право «Запуск пересчёта» и который видит все листы, выбрать «Пересчитать весь документ», затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'kz', N'Парақты тапсыруға болмайды: ол құжаттың басқа парақтарының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Тек осы парақты қайта есептеу көмектеспейді: осы жобада «Қайта есептеуді іске қосу» құқығы бар және барлық парақты көретін әріптесіңізден «Бүкіл құжатты қайта есептеу» әрекетін таңдауды сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
    (N'inspector.issues.why.staleSource', N'ru', N'Лист использует результаты другого листа, которые устарели; пересчёт одного этого листа их не обновит.'),
    (N'inspector.issues.why.staleSource', N'kz', N'Парақ басқа парақтың ескірген нәтижелерін пайдаланады; тек осы парақты қайта есептеу оларды жаңартпайды.'),
    (N'inspector.issues.why.neverCalculated', N'ru', N'Этот месяц ещё ни разу не рассчитывался; пересчитайте, иначе лист не подать.'),
    (N'inspector.issues.why.neverCalculated', N'kz', N'Бұл ай әлі бірде-бір рет есептелмеген; қайта есептеңіз, әйтпесе парақты тапсыру мүмкін емес.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:never-calculated ── кінець секції ──

-- CALC:never-calculated ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.neverCalculated', N'en', N'The sheet cannot be submitted: it was never calculated for this month, so it has no results for the data entered. Press Recalculate, wait until it ends, then submit again.', 1),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'en', N'The sheet cannot be submitted: it was never calculated for this month, so it has no results for the data entered. You have no right to recalculate: ask someone who may view the whole project to press Recalculate, then submit again.', 1),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'en', N'The sheet cannot be submitted: it uses results of the sheet "{sheetCode}", and those are out of date or not calculated yet. Recalculating this sheet does not help: open the sheet "{sheetCode}", press Recalculate, wait until it ends, then submit this sheet again.', 1),
    (N'err.ECR-SUB-4221.staleSources', N'en', N'The sheet cannot be submitted: it uses results of other sheets of the document, and those are out of date or not calculated yet. Recalculating this sheet alone does not help: choose "Recalculate whole document" in the document menu, wait until it ends, then submit the sheet again.', 1),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'en', N'The sheet cannot be submitted: it uses results of other sheets of the document, and those are out of date or not calculated yet. Recalculating this sheet alone does not help: ask a colleague who has the permission "Run a recalculation" in this project and sees all sheets to choose "Recalculate whole document", then submit the sheet again.', 1),
    (N'inspector.issues.why.staleSource', N'en', N'The sheet uses results of another sheet that are out of date; recalculating this sheet alone does not refresh them.', 1),
    (N'inspector.issues.why.neverCalculated', N'en', N'This month was never calculated; recalculate it, otherwise the sheet cannot be submitted.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:never-calculated ── кінець секції ──
