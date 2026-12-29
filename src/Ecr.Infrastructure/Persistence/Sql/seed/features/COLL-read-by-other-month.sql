-- COLL:read-by-other-month ── ru/kz: a value kept under another month changed; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.ReadByOtherMonth', N'ru', N'Изменение в другом периоде'),
    (N'audit.originLabel.ReadByOtherMonth', N'kz', N'Басқа кезеңдегі өзгеріс'),
    (N'inspector.resultsOutOfDateOtherMonthHint', N'ru', N'В другом периоде изменено значение, которое читает расчёт этого периода (например, общее значение года), поэтому числа этого периода устарели. Если отметка остаётся, пересчитайте период кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateOtherMonthHint', N'kz', N'Осы кезеңнің есебі оқитын мән (мысалы, жылдың ортақ мәні) басқа кезеңде өзгертілді, сондықтан осы кезеңнің сандары ескірген. Белгі қалып қойса, кезеңді «Қайта есептеу» батырмасымен қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:read-by-other-month ── кінець секції ──
-- COLL:read-by-other-month ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.ReadByOtherMonth', N'en', N'Change in another period', 1),
    (N'inspector.resultsOutOfDateOtherMonthHint', N'en', N'A value that the calculation of this period reads was changed in another period (for example, a common value of the year), so the numbers of this period are out of date. If the mark stays, recalculate the period with the Recalculate button.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:read-by-other-month ── кінець секції ──
