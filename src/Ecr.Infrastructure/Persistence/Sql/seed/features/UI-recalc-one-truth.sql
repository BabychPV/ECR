-- UI:recalc-one-truth: after an edit the line above the table and the header say the same (F80)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.formulasReady.calculating', N'en', N'Formulas ready; methodologies are still being calculated', 1),
    (N'grid.formulasReady.otherMonths', N'en', N'Formulas ready; only other months are still being recalculated', 1),
    (N'grid.formulasReady.failed', N'en', N'Formulas ready, but the last recalculation of the document failed: see the calculation state at the top of the page', 1),
    (N'grid.formulasReady.stale', N'en', N'Formulas ready, but the results of the methodologies are out of date: recalculate the sheet', 1),
    (N'grid.formulasReady.unread', N'en', N'Formulas ready; whether the methodologies are calculated could not be read: reload the page', 1),
    (N'document.head.waitOtherMonths', N'en', N'Wait: recalculating other months', 1),
    (N'document.notices.submitWaitsOtherMonths', N'en', N'Other months of the document are still being recalculated — the sheet can be submitted or approved as soon as they finish (usually within a minute)', 1)
  ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.formulasReady.calculating', N'ru', N'Формулы готовы; методологии ещё рассчитываются'),
    (N'grid.formulasReady.calculating', N'kz', N'Формулалар дайын; әдістемелер әлі есептелуде'),
    (N'grid.formulasReady.otherMonths', N'ru', N'Формулы готовы; пересчитываются только другие месяцы'),
    (N'grid.formulasReady.otherMonths', N'kz', N'Формулалар дайын; тек басқа айлар қайта есептелуде'),
    (N'grid.formulasReady.failed', N'ru', N'Формулы готовы, но последний пересчёт документа не удался: смотрите состояние расчёта вверху страницы'),
    (N'grid.formulasReady.failed', N'kz', N'Формулалар дайын, бірақ құжатты соңғы қайта есептеу сәтсіз аяқталды: беттің жоғарғы жағындағы есептеу күйін қараңыз'),
    (N'grid.formulasReady.stale', N'ru', N'Формулы готовы, но результаты методологий устарели: пересчитайте лист'),
    (N'grid.formulasReady.stale', N'kz', N'Формулалар дайын, бірақ әдістемелердің нәтижелері ескірген: парақты қайта есептеңіз'),
    (N'grid.formulasReady.unread', N'ru', N'Формулы готовы; не удалось узнать, рассчитаны ли методологии: обновите страницу'),
    (N'grid.formulasReady.unread', N'kz', N'Формулалар дайын; әдістемелердің есептелгенін білу мүмкін болмады: бетті жаңартыңыз'),
    (N'document.head.waitOtherMonths', N'ru', N'Подождите: пересчёт других месяцев'),
    (N'document.head.waitOtherMonths', N'kz', N'Күтіңіз: басқа айлар қайта есептелуде'),
    (N'document.notices.submitWaitsOtherMonths', N'ru', N'Другие месяцы документа ещё пересчитываются — лист можно будет подать или утвердить сразу после окончания (обычно в течение минуты)'),
    (N'document.notices.submitWaitsOtherMonths', N'kz', N'Құжаттың басқа айлары әлі қайта есептелуде — аяқталған соң парақты бірден тапсыруға немесе бекітуге болады (әдетте бір минут ішінде)')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
