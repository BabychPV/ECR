-- WF:source-refresh ── integ-submitted-sheet-receives-pi: a submitted sheet still gets PI data and recalculates; the reviewer
-- can ask for a fresh PI collection (human 21.12, DESIGN-submitted-sheet-pi.md, UI variant V1). ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.eventAction.SourceRefreshed', N'en', N'Updated from PI after submission', 1),
    (N'workflow.sourceRefreshedCells', N'en', N'Cells changed: {count}', 1),
    (N'workflow.refreshFromPi', N'en', N'Refresh from PI', 1),
    (N'workflow.refreshFromPiHint', N'en', N'Collects the latest PI data for this period, writes it into the sheet and recalculates. The sheet stays submitted.', 1),
    (N'workflow.refreshFromPiStep.collect', N'en', N'Refresh from PI · 1/3 collecting…', 1),
    (N'workflow.refreshFromPiStep.materialize', N'en', N'Refresh from PI · 2/3 writing values…', 1),
    (N'workflow.refreshFromPiStep.recalculate', N'en', N'Refresh from PI · 3/3 recalculating…', 1),
    (N'workflow.refreshFromPiDone', N'en', N'Updated from PI: {count} cells changed', 1),
    (N'workflow.refreshFromPiFailed', N'en', N'Refresh from PI failed. The job log has the reason.', 1),
    (N'workflow.changedFromPiChip', N'en', N'Changed from PI after submission: {count}', 1),
    (N'workflow.changedFromPiChipHint', N'en', N'Highlight the cells PI changed after submission', 1),
    (N'workflow.changedFromPiCell', N'en', N'From PI {at}: was {old} → now {new}', 1),
    (N'workflow.piNewRowPending', N'en', N'PI has a new row — it will be added after the sheet is returned to work', 1),
    (N'err.ECR-DOC-0409.refreshNotAllowed', N'en', N'This period cannot be refreshed from PI: the sheet is approved or the period is closed.', 1),
    (N'err.ECR-DOC-0422.noSourceBindings', N'en', N'This document has no PI bindings for the period — there is nothing to refresh.', 1),
    (N'err.ECR-SUB-4221.sourceRefreshPending', N'en', N'A refresh from PI or its recalculation is still running for this period. Approve when it finishes.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.eventAction.SourceRefreshed', N'ru', N'Обновлено из PI после подачи'),
    (N'workflow.eventAction.SourceRefreshed', N'kz', N'Тапсырудан кейін PI-ден жаңартылды'),
    (N'workflow.sourceRefreshedCells', N'ru', N'Изменено ячеек: {count}'),
    (N'workflow.sourceRefreshedCells', N'kz', N'Өзгерген ұяшықтар: {count}'),
    (N'workflow.refreshFromPi', N'ru', N'Обновить из PI'),
    (N'workflow.refreshFromPi', N'kz', N'PI-ден жаңарту'),
    (N'workflow.refreshFromPiHint', N'ru', N'Собирает последние данные PI за этот период, записывает их в лист и пересчитывает. Лист остаётся поданным.'),
    (N'workflow.refreshFromPiHint', N'kz', N'Осы кезеңге PI-дің соңғы деректерін жинап, параққа жазады және қайта есептейді. Парақ тапсырылған күйде қалады.'),
    (N'workflow.refreshFromPiStep.collect', N'ru', N'Обновить из PI · 1/3 сбор…'),
    (N'workflow.refreshFromPiStep.collect', N'kz', N'PI-ден жаңарту · 1/3 жинау…'),
    (N'workflow.refreshFromPiStep.materialize', N'ru', N'Обновить из PI · 2/3 запись значений…'),
    (N'workflow.refreshFromPiStep.materialize', N'kz', N'PI-ден жаңарту · 2/3 мәндерді жазу…'),
    (N'workflow.refreshFromPiStep.recalculate', N'ru', N'Обновить из PI · 3/3 пересчёт…'),
    (N'workflow.refreshFromPiStep.recalculate', N'kz', N'PI-ден жаңарту · 3/3 қайта есептеу…'),
    (N'workflow.refreshFromPiDone', N'ru', N'Обновлено из PI: изменено ячеек — {count}'),
    (N'workflow.refreshFromPiDone', N'kz', N'PI-ден жаңартылды: өзгерген ұяшықтар — {count}'),
    (N'workflow.refreshFromPiFailed', N'ru', N'Обновление из PI не удалось. Причина — в журнале задач.'),
    (N'workflow.refreshFromPiFailed', N'kz', N'PI-ден жаңарту сәтсіз аяқталды. Себебі — тапсырмалар журналында.'),
    (N'workflow.changedFromPiChip', N'ru', N'Изменено из PI после подачи: {count}'),
    (N'workflow.changedFromPiChip', N'kz', N'Тапсырудан кейін PI-ден өзгертілді: {count}'),
    (N'workflow.changedFromPiChipHint', N'ru', N'Подсветить ячейки, которые PI изменил после подачи'),
    (N'workflow.changedFromPiChipHint', N'kz', N'Тапсырудан кейін PI өзгерткен ұяшықтарды ерекшелеу'),
    (N'workflow.changedFromPiCell', N'ru', N'Из PI {at}: было {old} → стало {new}'),
    (N'workflow.changedFromPiCell', N'kz', N'PI-ден {at}: болған {old} → болды {new}'),
    (N'workflow.piNewRowPending', N'ru', N'В PI есть новая строка — она добавится после возврата листа в работу'),
    (N'workflow.piNewRowPending', N'kz', N'PI-де жаңа жол бар — ол парақ жұмысқа қайтарылғаннан кейін қосылады'),
    (N'err.ECR-DOC-0409.refreshNotAllowed', N'ru', N'Этот период нельзя обновить из PI: лист утверждён или период закрыт.'),
    (N'err.ECR-DOC-0409.refreshNotAllowed', N'kz', N'Бұл кезеңді PI-ден жаңартуға болмайды: парақ бекітілген немесе кезең жабық.'),
    (N'err.ECR-DOC-0422.noSourceBindings', N'ru', N'У документа нет привязок PI за этот период — обновлять нечего.'),
    (N'err.ECR-DOC-0422.noSourceBindings', N'kz', N'Құжатта осы кезеңге PI байланыстары жоқ — жаңартатын ештеңе жоқ.'),
    (N'err.ECR-SUB-4221.sourceRefreshPending', N'ru', N'Для этого периода ещё идёт обновление из PI или его пересчёт. Утвердите после завершения.'),
    (N'err.ECR-SUB-4221.sourceRefreshPending', N'kz', N'Бұл кезең үшін PI-ден жаңарту немесе оны қайта есептеу әлі жүріп жатыр. Аяқталғаннан кейін бекітіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- WF:source-refresh ── end of section ──
