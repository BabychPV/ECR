-- DOC-issue-recalc-action ── ru/kz: Issues — «Перерахувати» замість «Перейти» для зауваження «результати застаріли» (P-1204-ISSUE-RECALC-ACTION) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.recalculate', N'ru', N'Пересчитать'),
    (N'inspector.issues.recalculate', N'kz', N'Қайта есептеу')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-issue-recalc-action ── кінець секції ──
-- DOC-issue-recalc-action ── en: Issues — «Recalculate» для зауваження «результати застаріли» ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.recalculate', N'en', N'Recalculate', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-issue-recalc-action ── кінець секції ──