-- CALCSUBJ:rejected-rows ── ru/kz: sync-months-outside-project (AC-2, AC-D) — rejected rows of a month with a reason each ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'flaring.noResult', N'ru', N'Нет результата'),
    (N'flaring.noResult', N'kz', N'Нәтиже жоқ'),
    (N'flaring.noResultHint', N'ru', N'Расчёт за {period} не дал результата.'),
    (N'flaring.noResultHint', N'kz', N'{period} кезеңінің есебі нәтиже бермеді.'),
    (N'flaring.lastRunFailed', N'ru', N'Последний расчёт не удался'),
    (N'flaring.lastRunFailed', N'kz', N'Соңғы есеп сәтсіз аяқталды'),
    (N'flaring.lastRunFailedHint', N'ru', N'Последний расчёт за {period} не дал результата. Показаны числа более раннего расчёта — они могут не учитывать последних данных.'),
    (N'flaring.lastRunFailedHint', N'kz', N'{period} кезеңінің соңғы есебі нәтиже бермеді. Ертерек есептің сандары көрсетілген — олар соңғы деректерді ескермеуі мүмкін.'),
    (N'flaring.failed.rowsRejected', N'ru', N'Отклонено строк источника: {count}. Причины — в «Отклонённые строки».'),
    (N'flaring.failed.rowsRejected', N'kz', N'Қабылданбаған дереккөз жолдары: {count}. Себептері — «Қабылданбаған жолдар» бөлімінде.'),
    (N'flaring.failed.sourceProjectMissing', N'ru', N'На {year} год не задан проект-источник документов. Укажите его в настройках расчёта и пересчитайте.'),
    (N'flaring.failed.sourceProjectMissing', N'kz', N'{year} жылға құжаттар көзі болатын жоба көрсетілмеген. Оны есеп баптауларында көрсетіп, қайта есептеңіз.'),
    (N'flaring.failed.sourceProjectArchived', N'ru', N'Проект-источник документов на {year} год находится в архиве. Укажите другой в настройках расчёта и пересчитайте.'),
    (N'flaring.failed.sourceProjectArchived', N'kz', N'{year} жылға арналған құжаттар көзі болатын жоба мұрағатта. Есеп баптауларында басқасын көрсетіп, қайта есептеңіз.'),
    (N'flaring.failed.windowClosed', N'ru', N'Окно проекта закрылось во время расчёта, поэтому его результаты не записаны. Администратор может продлить окно проекта.'),
    (N'flaring.failed.windowClosed', N'kz', N'Есептеу кезінде жоба терезесі жабылды, сондықтан оның нәтижелері жазылмады. Әкімші жоба терезесін ұзарта алады.'),
    (N'flaring.failed.unknown', N'ru', N'Пересчитайте месяц; если это повторится, обратитесь к администратору.'),
    (N'flaring.failed.unknown', N'kz', N'Айды қайта есептеңіз; бұл қайталанса, әкімшіге хабарласыңыз.'),
    (N'flaring.notCalculated', N'ru', N'Период ещё не рассчитан: утверждать нечего'),
    (N'flaring.notCalculated', N'kz', N'Кезең әлі есептелмеген: бекітетін ештеңе жоқ'),
    (N'flaring.rejectedRows', N'ru', N'Отклонённые строки: {count}'),
    (N'flaring.rejectedRows', N'kz', N'Қабылданбаған жолдар: {count}'),
    (N'flaring.rejectedTitle', N'ru', N'Отклонённые строки за {period}'),
    (N'flaring.rejectedTitle', N'kz', N'{period} кезеңінің қабылданбаған жолдары'),
    (N'flaring.rejectedShown', N'ru', N'Показаны первые {shown} из {total}. Чтобы увидеть остальные, устраните показанные причины и пересчитайте месяц.'),
    (N'flaring.rejectedShown', N'kz', N'{total} жолдың алғашқы {shown} жолы көрсетілген. Қалғанын көру үшін көрсетілген себептерді жойып, айды қайта есептеңіз.'),
    (N'flaring.rejected.col.number', N'ru', N'№'),
    (N'flaring.rejected.col.number', N'kz', N'№'),
    (N'flaring.rejected.col.row', N'ru', N'Строка источника'),
    (N'flaring.rejected.col.row', N'kz', N'Дереккөз жолы'),
    (N'flaring.rejected.col.reason', N'ru', N'Причина'),
    (N'flaring.rejected.col.reason', N'kz', N'Себеп'),
    (N'flaring.rejected.none', N'ru', N'Отклонённых строк нет'),
    (N'flaring.rejected.sourceMissing', N'ru', N'Нет данных документа-источника «{source}» за {period}. Заполните его и пересчитайте месяц.'),
    (N'flaring.rejected.sourceMissing', N'kz', N'{period} кезеңіне «{source}» дереккөз құжатының деректері жоқ. Оны толтырып, айды қайта есептеңіз.'),
    (N'flaring.rejected.rule', N'ru', N'Отклонено правилами расчёта: {rule}. Исправьте строку в источнике или само правило и пересчитайте.'),
    (N'flaring.rejected.rule', N'kz', N'Есеп ережелері қабылдамады: {rule}. Дереккөздегі жолды немесе ереженің өзін түзетіп, қайта есептеңіз.'),
    (N'flaring.rejected.none', N'kz', N'Қабылданбаған жолдар жоқ')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:rejected-rows ── кінець секції ──

-- CALCSUBJ:rejected-rows ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'flaring.noResult', N'en', N'No result', 1),
    (N'flaring.noResultHint', N'en', N'The calculation for {period} gave no result.', 1),
    (N'flaring.lastRunFailed', N'en', N'Last run failed', 1),
    (N'flaring.lastRunFailedHint', N'en', N'The last calculation for {period} gave no result. The numbers shown come from an earlier calculation and may not include the latest data.', 1),
    (N'flaring.failed.rowsRejected', N'en', N'Source rows rejected: {count}. The reasons are under «Rejected rows».', 1),
    (N'flaring.failed.sourceProjectMissing', N'en', N'No source project of documents is set for {year}. Set it in the calculation settings and recalculate.', 1),
    (N'flaring.failed.sourceProjectArchived', N'en', N'The source project of documents for {year} is archived. Set another one in the calculation settings and recalculate.', 1),
    (N'flaring.failed.windowClosed', N'en', N'The project window closed during the calculation, so its results were not written. An administrator can extend the project window.', 1),
    (N'flaring.failed.unknown', N'en', N'Recalculate the month; if it happens again, contact the administrator.', 1),
    (N'flaring.notCalculated', N'en', N'The period is not calculated yet: there is nothing to approve', 1),
    (N'flaring.rejectedRows', N'en', N'Rejected rows: {count}', 1),
    (N'flaring.rejectedTitle', N'en', N'Rejected rows for {period}', 1),
    (N'flaring.rejectedShown', N'en', N'The first {shown} of {total} are shown. Fix the causes shown and recalculate the month to see the rest.', 1),
    (N'flaring.rejected.col.number', N'en', N'No.', 1),
    (N'flaring.rejected.col.row', N'en', N'Source row', 1),
    (N'flaring.rejected.col.reason', N'en', N'Reason', 1),
    (N'flaring.rejected.none', N'en', N'No rejected rows', 1),
    (N'flaring.rejected.sourceMissing', N'en', N'No data in the source document «{source}» for {period}. Fill it in and recalculate the month.', 1),
    (N'flaring.rejected.rule', N'en', N'Rejected by the calculation rules: {rule}. Correct the row in the source or the rule, then recalculate.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:rejected-rows ── кінець секції ──
