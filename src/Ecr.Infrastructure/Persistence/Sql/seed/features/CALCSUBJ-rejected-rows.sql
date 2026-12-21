-- CALCSUBJ:rejected-rows ── ru/kz: fx-flert-sync-months-outside-project (AC-2, AC-D) — rejected rows of a month with a reason each ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'flaring.noResult', N'ru', N'Нет результата'),
    (N'flaring.noResult', N'kz', N'Нәтиже жоқ'),
    (N'flaring.noResultHint', N'ru', N'Расчёт за {period} не дал результата: методология отклонила все строки. Причины — в «Отклонённые строки».'),
    (N'flaring.noResultHint', N'kz', N'{period} кезеңінің есебі нәтиже бермеді: әдістеме барлық жолды қабылдамады. Себептері — «Қабылданбаған жолдар» бөлімінде.'),
    (N'flaring.lastRunFailed', N'ru', N'Последний расчёт не удался'),
    (N'flaring.lastRunFailed', N'kz', N'Соңғы есеп сәтсіз аяқталды'),
    (N'flaring.lastRunFailedHint', N'ru', N'Последний расчёт за {period} не дал результата. Показаны числа более раннего расчёта — они не учитывают последних данных.'),
    (N'flaring.lastRunFailedHint', N'kz', N'{period} кезеңінің соңғы есебі нәтиже бермеді. Ертерек есептің сандары көрсетілген — олар соңғы деректерді ескермейді.'),
    (N'flaring.notCalculated', N'ru', N'Период ещё не рассчитан: утверждать нечего'),
    (N'flaring.notCalculated', N'kz', N'Кезең әлі есептелмеген: бекітетін ештеңе жоқ'),
    (N'flaring.rejectedRows', N'ru', N'Отклонённые строки: {count}'),
    (N'flaring.rejectedRows', N'kz', N'Қабылданбаған жолдар: {count}'),
    (N'flaring.rejectedTitle', N'ru', N'Отклонённые строки за {period}'),
    (N'flaring.rejectedTitle', N'kz', N'{period} кезеңінің қабылданбаған жолдары'),
    (N'flaring.rejectedShown', N'ru', N'Показаны первые {shown} из {total}.'),
    (N'flaring.rejectedShown', N'kz', N'{total} жолдың алғашқы {shown} жолы көрсетілген.'),
    (N'flaring.rejected.col.number', N'ru', N'№'),
    (N'flaring.rejected.col.number', N'kz', N'№'),
    (N'flaring.rejected.col.row', N'ru', N'Строка источника'),
    (N'flaring.rejected.col.row', N'kz', N'Дереккөз жолы'),
    (N'flaring.rejected.col.reason', N'ru', N'Причина'),
    (N'flaring.rejected.col.reason', N'kz', N'Себеп'),
    (N'flaring.rejected.none', N'ru', N'Отклонённых строк нет'),
    (N'flaring.rejected.sourceMissing', N'ru', N'Нет данных документа-источника «{source}» за {period}: строка не рассчитана. Заполните документ за этот месяц и пересчитайте.'),
    (N'flaring.rejected.sourceMissing', N'kz', N'{period} кезеңіне «{source}» дереккөз құжатының деректері жоқ: жол есептелмеді. Осы айдың құжатын толтырып, қайта есептеңіз.'),
    (N'flaring.rejected.rule', N'ru', N'Строку отклонило правило методологии: {rule}'),
    (N'flaring.rejected.rule', N'kz', N'Жолды әдістеме ережесі қабылдамады: {rule}'),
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
    (N'flaring.noResultHint', N'en', N'The calculation for {period} gave no result: the methodology rejected every row. The reasons are under «Rejected rows».', 1),
    (N'flaring.lastRunFailed', N'en', N'Last run failed', 1),
    (N'flaring.lastRunFailedHint', N'en', N'The last calculation for {period} gave no result. The numbers shown come from an earlier calculation and do not include the latest data.', 1),
    (N'flaring.notCalculated', N'en', N'The period is not calculated yet: there is nothing to approve', 1),
    (N'flaring.rejectedRows', N'en', N'Rejected rows: {count}', 1),
    (N'flaring.rejectedTitle', N'en', N'Rejected rows for {period}', 1),
    (N'flaring.rejectedShown', N'en', N'The first {shown} of {total} are shown.', 1),
    (N'flaring.rejected.col.number', N'en', N'No.', 1),
    (N'flaring.rejected.col.row', N'en', N'Source row', 1),
    (N'flaring.rejected.col.reason', N'en', N'Reason', 1),
    (N'flaring.rejected.none', N'en', N'No rejected rows', 1),
    (N'flaring.rejected.sourceMissing', N'en', N'No data in the source document «{source}» for {period}: the row was not calculated. Fill in the document for that month and recalculate.', 1),
    (N'flaring.rejected.rule', N'en', N'The row was rejected by a methodology rule: {rule}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:rejected-rows ── кінець секції ──
