-- Q17c: sweepJobKind ── ru/kz: Q-17, підпис задачі прибирання витіснених результатів розрахунку; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.kind.supersededResultsSweep', N'ru', N'Очистка вытесненных результатов расчёта'),
    (N'jobs.supersededResultsSweep.kept', N'ru', N'Числа удалённых копий листов ещё входят в отчёты: {count}. Они остались, потому что в их месяце есть утверждённый лист, а утверждённый месяц сам не меняется. Что сделать: верните в работу утверждённые листы этого месяца; следующая ночная очистка или пересчёт месяца уберёт эти числа, после чего утвердите листы снова. Какие это документы и месяцы, скажет администратор: первые 20 указаны в записи задачи (itg.MaintenanceRun, keptIn).'),
    (N'jobs.kind.supersededResultsSweep', N'kz', N'Ығыстырылған есептеу нәтижелерін тазарту'),
    (N'jobs.supersededResultsSweep.kept', N'kz', N'Жойылған парақ көшірмелерінің сандары есептерге әлі кіреді: {count}. Олар қалды, себебі сол айда бекітілген парақ бар, ал бекітілген ай өздігінен өзгермейді. Не істеу керек: сол айдың бекітілген парақтарын жұмысқа қайтарыңыз; келесі түнгі тазарту немесе айды қайта есептеу бұл сандарды алып тастайды, содан кейін парақтарды қайта бекітіңіз. Қай құжаттар мен айлар екенін әкімші айтады: алғашқы 20-сы тапсырма жазбасында көрсетілген (itg.MaintenanceRun, keptIn).')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- Q17c: sweepJobKind ── кінець секції ──
-- Q17c: sweepJobKind ── Q-17: підпис типу фонової задачі SupersededResultsSweepJob у /admin/jobs; ru/kz — порцією Q17c нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.kind.supersededResultsSweep', N'en', N'Superseded calculation results cleanup', 1),
    (N'jobs.supersededResultsSweep.kept', N'en', N'Numbers of deleted copies of sheets are still in the reports: {count}. They stay because their month has an approved sheet, and an approved month does not change by itself. What to do: return the approved sheets of that month to work; the next clean-up at night or a recalculation of the month removes these numbers, then approve the sheets again. The administrator can tell which documents and months these are: the first 20 are in the record of the job (itg.MaintenanceRun, keptIn).', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- Q17c: sweepJobKind ── кінець секції ──
