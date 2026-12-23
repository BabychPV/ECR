-- METH:implicit-registry-use ── ru/kz: "where used" kind of a methodology's row activity filter; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'usageKind.methodologyRowFilter', N'ru', N'Фильтр строк методики'),
    (N'usageKind.methodologyRowFilter', N'kz', N'Әдістеме жолдарының сүзгісі')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- METH:implicit-registry-use ── кінець секції ──
-- METH:implicit-registry-use ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'usageKind.methodologyRowFilter', N'en', N'Methodology row filter', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- METH:implicit-registry-use ── кінець секції ──
