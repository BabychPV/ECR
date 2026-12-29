-- F335:compared-sheets ── a refused submission says in which sheet the other number of a comparison is. ──
-- ⚠ kz — working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'validation.check.otherSheet', N'ru', N'Второе число — в таблице «{table}» листа «{sheet}».'),
    (N'validation.check.otherSheet', N'kz', N'Екінші сан «{sheet}» парағының «{table}» кестесінде.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'validation.check.otherSheet', N'en', N'The other number is in table "{table}" of sheet "{sheet}".', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- F335:compared-sheets ── кінець секції ──
