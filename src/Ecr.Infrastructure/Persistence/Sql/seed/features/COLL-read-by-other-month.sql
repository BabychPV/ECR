-- COLL:read-by-other-month ── ru/kz: a value kept under another month changed; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.ReadByOtherMonth', N'ru', N'Изменение в другом месяце'),
    (N'audit.originLabel.ReadByOtherMonth', N'kz', N'Басқа айдағы өзгеріс'),
    (N'inspector.resultsOutOfDateOtherMonthHint', N'ru', N'В другом месяце изменено значение, которое читает расчёт этого месяца (например, общее значение года), поэтому числа этого месяца устарели. Если отметка остаётся, пересчитайте месяц кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateOtherMonthHint', N'kz', N'Осы айдың есебі оқитын мән (мысалы, жылдың ортақ мәні) басқа айда өзгертілді, сондықтан осы айдың сандары ескірген. Белгі қалып қойса, айды «Қайта есептеу» батырмасымен қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:read-by-other-month ── кінець секції ──
-- COLL:read-by-other-month ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.ReadByOtherMonth', N'en', N'Change in another month', 1),
    (N'inspector.resultsOutOfDateOtherMonthHint', N'en', N'A value that the calculation of this month reads was changed in another month (for example, a common value of the year), so the numbers of this month are out of date. If the mark stays, recalculate the month with the Recalculate button.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:read-by-other-month ── кінець секції ──
