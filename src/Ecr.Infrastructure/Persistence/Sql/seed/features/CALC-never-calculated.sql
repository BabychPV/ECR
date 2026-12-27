-- CALC:never-calculated ── ru/kz fx-submit-never-calculated: a month nobody calculated isn't submitted; the text says what to do and who can ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.neverCalculated', N'ru', N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот период, поэтому в нём нет результатов по введённым данным. Период для пересчёта: {month}. Нажмите «Пересчитать», дождитесь окончания и подайте лист снова.'),
    (N'err.ECR-SUB-4221.neverCalculated', N'kz', N'Парақты тапсыруға болмайды: ол осы кезең үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. Қайта есептелетін кезең: {month}. «Қайта есептеу» батырмасын басып, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'ru', N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот период, поэтому в нём нет результатов по введённым данным. Период для пересчёта: {month}. У вас нет права на пересчёт: попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать», затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'kz', N'Парақты тапсыруға болмайды: ол осы кезең үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. Қайта есептелетін кезең: {month}. Сізде қайта есептеу құқығы жоқ: бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'ru', N'Лист нельзя подать: он использует результаты листа «{sheetCode}», а они устарели или ещё не рассчитаны. Период для пересчёта: {month}. Пересчёт этого листа не поможет: откройте лист «{sheetCode}», нажмите «Пересчитать», дождитесь окончания и подайте этот лист снова.'),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'kz', N'Парақты тапсыруға болмайды: ол «{sheetCode}» парағының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Қайта есептелетін кезең: {month}. Бұл парақты қайта есептеу көмектеспейді: «{sheetCode}» парағын ашып, «Қайта есептеу» батырмасын басыңыз, аяқталуын күтіңіз де, осы парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSources', N'ru', N'Лист нельзя подать: он использует результаты других листов документа, а они устарели или ещё не рассчитаны. Период для пересчёта: {month}. Пересчёт одного этого листа не поможет: выберите «Пересчитать весь документ» в меню документа, дождитесь окончания и подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSources', N'kz', N'Парақты тапсыруға болмайды: ол құжаттың басқа парақтарының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Қайта есептелетін кезең: {month}. Тек осы парақты қайта есептеу көмектеспейді: құжат мәзірінен «Бүкіл құжатты қайта есептеу» әрекетін таңдап, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'ru', N'Лист нельзя подать: он использует результаты других листов документа, а они устарели или ещё не рассчитаны. Период для пересчёта: {month}. Пересчёт одного этого листа не поможет: попросите коллегу, у которого в этом проекте есть право «Запуск пересчёта» и который видит все листы, выбрать «Пересчитать весь документ», затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'kz', N'Парақты тапсыруға болмайды: ол құжаттың басқа парақтарының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Қайта есептелетін кезең: {month}. Тек осы парақты қайта есептеу көмектеспейді: осы жобада «Қайта есептеуді іске қосу» құқығы бар және барлық парақты көретін әріптесіңізден «Бүкіл құжатты қайта есептеу» әрекетін таңдауды сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourceMonths', N'ru', N'Лист нельзя подать: он использует числа других периодов, а они устарели. Периоды для пересчёта: {months}. Пересчёт только этого периода не поможет: откройте каждый из них, выберите «Пересчитать весь документ» в меню документа, дождитесь окончания и подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSourceMonths', N'kz', N'Парақты тапсыруға болмайды: ол басқа кезеңдердің сандарын пайдаланады, ал олар ескірген. Қайта есептелетін кезеңдер: {months}. Тек осы кезеңді қайта есептеу көмектеспейді: олардың әрқайсысын ашып, құжат мәзірінен «Бүкіл құжатты қайта есептеу» әрекетін таңдаңыз, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourceMonthsNoRight', N'ru', N'Лист нельзя подать: он использует числа других периодов, а они устарели. Периоды для пересчёта: {months}. Пересчёт только этого периода не поможет: попросите коллегу, у которого в этом проекте есть право «Запуск пересчёта» и который видит все листы, открыть каждый из них и выбрать «Пересчитать весь документ», затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSourceMonthsNoRight', N'kz', N'Парақты тапсыруға болмайды: ол басқа кезеңдердің сандарын пайдаланады, ал олар ескірген. Қайта есептелетін кезеңдер: {months}. Тек осы кезеңді қайта есептеу көмектеспейді: осы жобада «Қайта есептеуді іске қосу» құқығы бар және барлық парақты көретін әріптесіңізден олардың әрқайсысын ашып, «Бүкіл құжатты қайта есептеу» әрекетін таңдауды сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourceMonthsHidden', N'ru', N'Лист нельзя подать: он использует числа других периодов, а они устарели. Не все эти периоды вам доступны. Пересчёт только этого периода не поможет: попросите коллегу, у которого в этом проекте есть право «Запуск пересчёта» и который видит все листы и периоды, нажать «Проверить» в этом периоде и пересчитать названные там периоды, затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSourceMonthsHidden', N'kz', N'Парақты тапсыруға болмайды: ол басқа кезеңдердің сандарын пайдаланады, ал олар ескірген. Бұл кезеңдердің бәрі сізге қолжетімді емес. Тек осы кезеңді қайта есептеу көмектеспейді: осы жобада «Қайта есептеуді іске қосу» құқығы бар және барлық парақ пен кезеңді көретін әріптесіңізден осы кезеңде «Тексеру» батырмасын басып, онда аталған кезеңдерді қайта есептеуді сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
    (N'inspector.issues.why.staleSourceMonths', N'ru', N'Лист использует числа других периодов, которые устарели; пересчёт только этого периода их не обновит.'),
    (N'inspector.issues.why.staleSourceMonths', N'kz', N'Парақ басқа кезеңдердің ескірген сандарын пайдаланады; тек осы кезеңді қайта есептеу оларды жаңартпайды.'),
    (N'inspector.issues.why.staleSource', N'ru', N'Лист использует результаты другого листа, которые устарели; пересчёт одного этого листа их не обновит.'),
    (N'inspector.issues.why.staleSource', N'kz', N'Парақ басқа парақтың ескірген нәтижелерін пайдаланады; тек осы парақты қайта есептеу оларды жаңартпайды.'),
    (N'inspector.issues.why.neverCalculated', N'ru', N'Этот период ещё ни разу не рассчитывался; пересчитайте, иначе лист не подать.'),
    (N'inspector.issues.why.neverCalculated', N'kz', N'Бұл кезең әлі бірде-бір рет есептелмеген; қайта есептеңіз, әйтпесе парақты тапсыру мүмкін емес.'),
    (N'workflow.submitResultsOld', N'ru', N'{period} пока нельзя подать: результаты листа устарели.'),
    (N'workflow.submitNeverCalculated', N'ru', N'{period} пока нельзя подать: лист ещё ни разу не рассчитывался за этот период, поэтому в нём нет результатов по введённым данным.'),
    (N'workflow.submitResultsOld', N'kz', N'{period} кезеңін әзірге тапсыруға болмайды: парақтың нәтижелері ескірген.'),
    (N'workflow.submitNeverCalculated', N'kz', N'{period} кезеңін әзірге тапсыруға болмайды: парақ осы кезең үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ.'),
    (N'workflow.submitNeverCalculated.recalculate', N'ru', N'Нажмите «Пересчитать» и дождитесь окончания: кнопка станет доступной сама.'),
    (N'workflow.submitNeverCalculated.recalculate', N'kz', N'«Қайта есептеу» батырмасын басып, аяқталуын күтіңіз: батырма өздігінен қолжетімді болады.'),
    (N'workflow.submitNeverCalculated.open', N'ru', N'Откройте {period}, нажмите «Пересчитать» и дождитесь окончания.'),
    (N'workflow.submitNeverCalculated.open', N'kz', N'{period} кезеңін ашып, «Қайта есептеу» батырмасын басыңыз да, аяқталуын күтіңіз.'),
    (N'workflow.submitNeverCalculated.narrow', N'ru', N'На узком экране документ доступен только для чтения: откройте его на более широком экране и нажмите «Пересчитать».'),
    (N'workflow.submitNeverCalculated.narrow', N'kz', N'Тар экранда құжатты тек қарауға болады: оны кеңірек экранда ашып, «Қайта есептеу» батырмасын басыңыз.'),
    (N'workflow.submitNeverCalculated.ask', N'ru', N'У вас нет права на пересчёт: попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать».'),
    (N'workflow.submitNeverCalculated.ask', N'kz', N'Сізде қайта есептеу құқығы жоқ: бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз.'),
    (N'document.head.recalculateFirst', N'ru', N'Сначала пересчитать'),
    (N'document.head.recalculateFirst', N'kz', N'Алдымен қайта есептеу'),
    (N'document.head.neverCalculated', N'ru', N'Ещё не рассчитано'),
    (N'document.head.neverCalculated', N'kz', N'Әлі есептелмеген')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:never-calculated ── кінець секції ──

-- CALC:never-calculated ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.neverCalculated', N'en', N'The sheet cannot be submitted: it was never calculated for this period, so it has no results for the data entered. Period to recalculate: {month}. Press Recalculate, wait until it ends, then submit again.', 1),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'en', N'The sheet cannot be submitted: it was never calculated for this period, so it has no results for the data entered. Period to recalculate: {month}. You have no right to recalculate: ask someone who may view the whole project to press Recalculate, then submit again.', 1),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'en', N'The sheet cannot be submitted: it uses results of the sheet "{sheetCode}", and those are out of date or not calculated yet. Period to recalculate: {month}. Recalculating this sheet does not help: open the sheet "{sheetCode}", press Recalculate, wait until it ends, then submit this sheet again.', 1),
    (N'err.ECR-SUB-4221.staleSources', N'en', N'The sheet cannot be submitted: it uses results of other sheets of the document, and those are out of date or not calculated yet. Period to recalculate: {month}. Recalculating this sheet alone does not help: choose "Recalculate whole document" in the document menu, wait until it ends, then submit the sheet again.', 1),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'en', N'The sheet cannot be submitted: it uses results of other sheets of the document, and those are out of date or not calculated yet. Period to recalculate: {month}. Recalculating this sheet alone does not help: ask a colleague who has the permission "Run a recalculation" in this project and sees all sheets to choose "Recalculate whole document", then submit the sheet again.', 1),
    (N'err.ECR-SUB-4221.staleSourceMonths', N'en', N'The sheet cannot be submitted: it uses numbers of other periods, and those are out of date. Periods to recalculate: {months}. Recalculating this period alone does not help: open each of them, choose "Recalculate whole document" in the document menu, wait until it ends, then submit the sheet again.', 1),
    (N'err.ECR-SUB-4221.staleSourceMonthsNoRight', N'en', N'The sheet cannot be submitted: it uses numbers of other periods, and those are out of date. Periods to recalculate: {months}. Recalculating this period alone does not help: ask a colleague who has the permission "Run a recalculation" in this project and sees all sheets to open each of them and choose "Recalculate whole document", then submit the sheet again.', 1),
    (N'err.ECR-SUB-4221.staleSourceMonthsHidden', N'en', N'The sheet cannot be submitted: it uses numbers of other periods, and those are out of date. You do not have access to all of these periods. Recalculating this period alone does not help: ask a colleague who has the permission "Run a recalculation" in this project and sees all sheets and periods to choose "Validate" in this period and recalculate the periods named there, then submit the sheet again.', 1),
    (N'inspector.issues.why.staleSourceMonths', N'en', N'The sheet uses numbers of other periods that are out of date; recalculating this period alone does not refresh them.', 1),
    (N'inspector.issues.why.staleSource', N'en', N'The sheet uses results of another sheet that are out of date; recalculating this sheet alone does not refresh them.', 1),
    (N'inspector.issues.why.neverCalculated', N'en', N'This period was never calculated; recalculate it, otherwise the sheet cannot be submitted.', 1),
    (N'workflow.submitResultsOld', N'en', N'{period} can''t be submitted yet: the results of the sheet are out of date.', 1),
    (N'workflow.submitNeverCalculated', N'en', N'{period} can''t be submitted yet: the sheet was never calculated for this period, so it has no results for the data entered.', 1),
    (N'workflow.submitNeverCalculated.recalculate', N'en', N'Press Recalculate and wait until it ends: the button becomes available by itself.', 1),
    (N'workflow.submitNeverCalculated.open', N'en', N'Open {period}, press Recalculate and wait until it ends.', 1),
    (N'workflow.submitNeverCalculated.narrow', N'en', N'On a narrow screen the document is read-only: open it on a wider screen and press Recalculate.', 1),
    (N'workflow.submitNeverCalculated.ask', N'en', N'You have no right to recalculate: ask someone who may view the whole project to press Recalculate.', 1),
    (N'document.head.recalculateFirst', N'en', N'Recalculate first', 1),
    (N'document.head.neverCalculated', N'en', N'Not calculated yet', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:never-calculated ── кінець секції ──

-- CALC:never-calculated -- changed texts: the refusal names the month to recalculate and the button --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-SUB-4221.neverCalculated', N'en',
     N'The sheet cannot be submitted: it was never calculated for this month, so it has no results for the data entered. Press Recalculate, wait until it ends, then submit again.',
     N'The sheet cannot be submitted: it was never calculated for this period, so it has no results for the data entered. Period to recalculate: {month}. Press Recalculate, wait until it ends, then submit again.'),
    (N'err.ECR-SUB-4221.neverCalculated', N'ru',
     N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот месяц, поэтому в нём нет результатов по введённым данным. Нажмите «Пересчитать», дождитесь окончания и подайте лист снова.',
     N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот период, поэтому в нём нет результатов по введённым данным. Период для пересчёта: {month}. Нажмите «Пересчитать», дождитесь окончания и подайте лист снова.'),
    (N'err.ECR-SUB-4221.neverCalculated', N'kz',
     N'Парақты тапсыруға болмайды: ол осы ай үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. «Қайта есептеу» батырмасын басып, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.',
     N'Парақты тапсыруға болмайды: ол осы кезең үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. Қайта есептелетін кезең: {month}. «Қайта есептеу» батырмасын басып, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'en',
     N'The sheet cannot be submitted: it was never calculated for this month, so it has no results for the data entered. You have no right to recalculate: ask someone who may view the whole project to press Recalculate, then submit again.',
     N'The sheet cannot be submitted: it was never calculated for this period, so it has no results for the data entered. Period to recalculate: {month}. You have no right to recalculate: ask someone who may view the whole project to press Recalculate, then submit again.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'ru',
     N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот месяц, поэтому в нём нет результатов по введённым данным. У вас нет права на пересчёт: попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать», затем подайте лист снова.',
     N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот период, поэтому в нём нет результатов по введённым данным. Период для пересчёта: {month}. У вас нет права на пересчёт: попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать», затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'kz',
     N'Парақты тапсыруға болмайды: ол осы ай үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. Сізде қайта есептеу құқығы жоқ: бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз, содан кейін парақты қайта тапсырыңыз.',
     N'Парақты тапсыруға болмайды: ол осы кезең үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. Қайта есептелетін кезең: {month}. Сізде қайта есептеу құқығы жоқ: бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'en',
     N'The sheet cannot be submitted: it uses results of the sheet "{sheetCode}", and those are out of date or not calculated yet. Recalculating this sheet does not help: open the sheet "{sheetCode}", press Recalculate, wait until it ends, then submit this sheet again.',
     N'The sheet cannot be submitted: it uses results of the sheet "{sheetCode}", and those are out of date or not calculated yet. Period to recalculate: {month}. Recalculating this sheet does not help: open the sheet "{sheetCode}", press Recalculate, wait until it ends, then submit this sheet again.'),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'ru',
     N'Лист нельзя подать: он использует результаты листа «{sheetCode}», а они устарели или ещё не рассчитаны. Пересчёт этого листа не поможет: откройте лист «{sheetCode}», нажмите «Пересчитать», дождитесь окончания и подайте этот лист снова.',
     N'Лист нельзя подать: он использует результаты листа «{sheetCode}», а они устарели или ещё не рассчитаны. Период для пересчёта: {month}. Пересчёт этого листа не поможет: откройте лист «{sheetCode}», нажмите «Пересчитать», дождитесь окончания и подайте этот лист снова.'),
    (N'err.ECR-SUB-4221.staleSourceSheet', N'kz',
     N'Парақты тапсыруға болмайды: ол «{sheetCode}» парағының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Бұл парақты қайта есептеу көмектеспейді: «{sheetCode}» парағын ашып, «Қайта есептеу» батырмасын басыңыз, аяқталуын күтіңіз де, осы парақты қайта тапсырыңыз.',
     N'Парақты тапсыруға болмайды: ол «{sheetCode}» парағының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Қайта есептелетін кезең: {month}. Бұл парақты қайта есептеу көмектеспейді: «{sheetCode}» парағын ашып, «Қайта есептеу» батырмасын басыңыз, аяқталуын күтіңіз де, осы парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSources', N'en',
     N'The sheet cannot be submitted: it uses results of other sheets of the document, and those are out of date or not calculated yet. Recalculating this sheet alone does not help: choose "Recalculate whole document" in the document menu, wait until it ends, then submit the sheet again.',
     N'The sheet cannot be submitted: it uses results of other sheets of the document, and those are out of date or not calculated yet. Period to recalculate: {month}. Recalculating this sheet alone does not help: choose "Recalculate whole document" in the document menu, wait until it ends, then submit the sheet again.'),
    (N'err.ECR-SUB-4221.staleSources', N'ru',
     N'Лист нельзя подать: он использует результаты других листов документа, а они устарели или ещё не рассчитаны. Пересчёт одного этого листа не поможет: выберите «Пересчитать весь документ» в меню документа, дождитесь окончания и подайте лист снова.',
     N'Лист нельзя подать: он использует результаты других листов документа, а они устарели или ещё не рассчитаны. Период для пересчёта: {month}. Пересчёт одного этого листа не поможет: выберите «Пересчитать весь документ» в меню документа, дождитесь окончания и подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSources', N'kz',
     N'Парақты тапсыруға болмайды: ол құжаттың басқа парақтарының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Тек осы парақты қайта есептеу көмектеспейді: құжат мәзірінен «Бүкіл құжатты қайта есептеу» әрекетін таңдап, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.',
     N'Парақты тапсыруға болмайды: ол құжаттың басқа парақтарының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Қайта есептелетін кезең: {month}. Тек осы парақты қайта есептеу көмектеспейді: құжат мәзірінен «Бүкіл құжатты қайта есептеу» әрекетін таңдап, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'en',
     N'The sheet cannot be submitted: it uses results of other sheets of the document, and those are out of date or not calculated yet. Recalculating this sheet alone does not help: ask a colleague who has the permission "Run a recalculation" in this project and sees all sheets to choose "Recalculate whole document", then submit the sheet again.',
     N'The sheet cannot be submitted: it uses results of other sheets of the document, and those are out of date or not calculated yet. Period to recalculate: {month}. Recalculating this sheet alone does not help: ask a colleague who has the permission "Run a recalculation" in this project and sees all sheets to choose "Recalculate whole document", then submit the sheet again.'),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'ru',
     N'Лист нельзя подать: он использует результаты других листов документа, а они устарели или ещё не рассчитаны. Пересчёт одного этого листа не поможет: попросите коллегу, у которого в этом проекте есть право «Запуск пересчёта» и который видит все листы, выбрать «Пересчитать весь документ», затем подайте лист снова.',
     N'Лист нельзя подать: он использует результаты других листов документа, а они устарели или ещё не рассчитаны. Период для пересчёта: {month}. Пересчёт одного этого листа не поможет: попросите коллегу, у которого в этом проекте есть право «Запуск пересчёта» и который видит все листы, выбрать «Пересчитать весь документ», затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.staleSourcesNoRight', N'kz',
     N'Парақты тапсыруға болмайды: ол құжаттың басқа парақтарының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Тек осы парақты қайта есептеу көмектеспейді: осы жобада «Қайта есептеуді іске қосу» құқығы бар және барлық парақты көретін әріптесіңізден «Бүкіл құжатты қайта есептеу» әрекетін таңдауды сұраңыз, содан кейін парақты қайта тапсырыңыз.',
     N'Парақты тапсыруға болмайды: ол құжаттың басқа парақтарының нәтижелерін пайдаланады, ал олар ескірген немесе әлі есептелмеген. Қайта есептелетін кезең: {month}. Тек осы парақты қайта есептеу көмектеспейді: осы жобада «Қайта есептеуді іске қосу» құқығы бар және барлық парақты көретін әріптесіңізден «Бүкіл құжатты қайта есептеу» әрекетін таңдауды сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.staleMethodologyResults', N'en',
     N'The sheet cannot be submitted: its results are out of date — the inputs of the document or its template version changed after the calculation run. Recalculate before submitting.',
     N'The sheet cannot be submitted: its results are out of date — the inputs of the document or its template version changed after the calculation run. Period to recalculate: {month}. Press Recalculate, wait until it ends, then submit again. If you have no right to recalculate, ask someone who may view the whole project to press Recalculate.'),
    (N'err.ECR-SUB-4221.staleMethodologyResults', N'ru',
     N'Лист нельзя подать: результаты устарели — входные данные документа или версия его шаблона изменились после запуска расчёта. Выполните пересчёт перед подачей.',
     N'Лист нельзя подать: результаты устарели — входные данные документа или версия его шаблона изменились после запуска расчёта. Период для пересчёта: {month}. Нажмите «Пересчитать», дождитесь окончания и подайте лист снова. Если у вас нет права на пересчёт, попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать».'),
    (N'err.ECR-SUB-4221.staleMethodologyResults', N'kz',
     N'Парақты тапсыруға болмайды: нәтижелер ескірген — құжаттың кіріс мәндері немесе үлгісінің нұсқасы есептеу іске қосылғаннан кейін өзгерді. Тапсыру алдында қайта есептеңіз.',
     N'Парақты тапсыруға болмайды: нәтижелер ескірген — құжаттың кіріс мәндері немесе үлгісінің нұсқасы есептеу іске қосылғаннан кейін өзгерді. Қайта есептелетін кезең: {month}. «Қайта есептеу» батырмасын басып, аяқталуын күтіңіз де, парақты қайта тапсырыңыз. Қайта есептеу құқығыңыз болмаса, бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- CALC:never-calculated -- end of section --
