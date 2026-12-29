-- REG:changed-origin ── ru/kz: names of the origins of a change that had none, and why a registry makes a month out of date; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.Integration', N'ru', N'Получено из источника'),
    (N'audit.originLabel.Integration', N'kz', N'Дереккөзден алынды'),
    (N'audit.originLabel.Permit', N'ru', N'Из разрешения'),
    (N'audit.originLabel.Permit', N'kz', N'Рұқсаттан алынды'),
    (N'audit.originLabel.RegistryChanged', N'ru', N'Изменение справочника'),
    (N'audit.originLabel.RegistryChanged', N'kz', N'Анықтамалықтың өзгеруі'),
    (N'inspector.resultsOutOfDateRegistryHint', N'ru', N'После расчёта изменили справочник, который читают формулы этого периода, поэтому числа периода могли устареть. Пересчитайте период кнопкой «Пересчитать». Утверждённый период сохраняет свои числа, пока его не вернут в работу.'),
    (N'inspector.resultsOutOfDateRegistryHint', N'kz', N'Есептен кейін осы кезеңнің формулалары оқитын анықтамалық өзгертілді, сондықтан кезеңнің сандары ескірген болуы мүмкін. Кезеңді «Қайта есептеу» батырмасымен қайта есептеңіз. Бекітілген кезең жұмысқа қайтарылғанша өз сандарын сақтайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- REG:changed-origin ── кінець секції ──
-- REG:changed-origin ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.Integration', N'en', N'Received from a source', 1),
    (N'audit.originLabel.Permit', N'en', N'From a permit', 1),
    (N'audit.originLabel.RegistryChanged', N'en', N'Registry changed', 1),
    (N'inspector.resultsOutOfDateRegistryHint', N'en', N'A registry that the formulas of this period read was changed after the calculation, so the numbers of the period may be out of date. Recalculate the period with the Recalculate button. An approved period keeps its numbers until it is returned to work.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- REG:changed-origin ── кінець секції ──
