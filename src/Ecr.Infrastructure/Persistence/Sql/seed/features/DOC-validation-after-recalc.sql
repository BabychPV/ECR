-- DOC:validation-after-recalc ── ru/kz: підпис групи «рядки не вошли в расчёт», коли це рядки в кількох місяцях (рядко-місяці) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.rowMonths.one', N'ru', N'{count} строк × мес.'),
    (N'inspector.issues.rowMonths.few', N'ru', N'{count} строк × мес.'),
    (N'inspector.issues.rowMonths.many', N'ru', N'{count} строк × мес.'),
    (N'inspector.issues.rowMonths.other', N'ru', N'{count} строк × мес.'),
    (N'inspector.issues.rowMonths.one', N'kz', N'{count} жол × ай'),
    (N'inspector.issues.rowMonths.few', N'kz', N'{count} жол × ай'),
    (N'inspector.issues.rowMonths.many', N'kz', N'{count} жол × ай'),
    (N'inspector.issues.rowMonths.other', N'kz', N'{count} жол × ай')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC:validation-after-recalc ── кінець секції ──

-- DOC:validation-after-recalc ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.rowMonths.one', N'en', N'{count} row-months (rows × months)', 1),
    (N'inspector.issues.rowMonths.few', N'en', N'{count} row-months (rows × months)', 1),
    (N'inspector.issues.rowMonths.many', N'en', N'{count} row-months (rows × months)', 1),
    (N'inspector.issues.rowMonths.other', N'en', N'{count} row-months (rows × months)', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:validation-after-recalc ── кінець секції ──
