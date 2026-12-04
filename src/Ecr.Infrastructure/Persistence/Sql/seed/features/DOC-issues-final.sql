-- DOC-issues-year-actions ── ru/kz: Issues — «Перейти на аркуш» для пункту іншого аркуша без власної дії (P-1204-ISSUES-FINAL) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.goToSheet', N'ru', N'Перейти на лист'),
    (N'inspector.issues.goToSheet', N'kz', N'Параққа өту')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-issues-year-actions ── кінець секції ──
-- DOC-issues-year-actions ── en: Issues — «Go to sheet» ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.goToSheet', N'en', N'Go to sheet', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-issues-year-actions ── кінець секції ──
