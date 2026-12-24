-- CALC:never-calculated ── ru/kz fx-submit-never-calculated: a month nobody calculated isn't submitted; the text says what to do and who can ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.neverCalculated', N'ru', N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот месяц, поэтому в нём нет результатов по введённым данным. Нажмите «Пересчитать», дождитесь окончания и подайте лист снова.'),
    (N'err.ECR-SUB-4221.neverCalculated', N'kz', N'Парақты тапсыруға болмайды: ол осы ай үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. «Қайта есептеу» батырмасын басып, аяқталуын күтіңіз де, парақты қайта тапсырыңыз.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'ru', N'Лист нельзя подать: он ещё ни разу не рассчитывался за этот месяц, поэтому в нём нет результатов по введённым данным. У вас нет права на пересчёт: попросите того, кому доступен для просмотра весь проект, нажать «Пересчитать», затем подайте лист снова.'),
    (N'err.ECR-SUB-4221.neverCalculatedNoRight', N'kz', N'Парақты тапсыруға болмайды: ол осы ай үшін әлі бірде-бір рет есептелмеген, сондықтан енгізілген деректер бойынша нәтиже жоқ. Сізде қайта есептеу құқығы жоқ: бүкіл жобаны көре алатын адамнан «Қайта есептеу» батырмасын басуды сұраңыз, содан кейін парақты қайта тапсырыңыз.'),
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
    (N'inspector.issues.why.neverCalculated', N'en', N'This month was never calculated; recalculate it, otherwise the sheet cannot be submitted.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:never-calculated ── кінець секції ──
