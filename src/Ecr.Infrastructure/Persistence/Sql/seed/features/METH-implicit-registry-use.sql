-- METH:implicit-registry-use ── ru/kz: "where used" kind of a methodology's row activity filter; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'usageKind.methodologyRowFilter', N'ru', N'Фильтр строк методики'),
    (N'usageKind.methodologyRowFilter', N'kz', N'Әдістеме жолдарының сүзгісі'),
    (N'usageKind.methodologyIndirectRead', N'ru', N'Методика читает косвенно (колонка-ссылка, другой справочник, библиотека, значение по умолчанию)'),
    (N'usageKind.methodologyIndirectRead', N'kz', N'Әдістеме жанама оқиды (сілтеме бағаны, басқа анықтамалық, кітапхана, әдепкі мән)'),
    (N'usageKind.methodologyPossibleRead', N'ru', N'Методика, возможно, читает через колонку-ссылку'),
    (N'usageKind.methodologyPossibleRead', N'kz', N'Әдістеме сілтеме бағаны арқылы оқуы мүмкін')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- METH:implicit-registry-use ── кінець секції ──
-- METH:implicit-registry-use ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'usageKind.methodologyRowFilter', N'en', N'Methodology row filter', 1),
    (N'usageKind.methodologyIndirectRead', N'en', N'Read by a methodology indirectly (lookup column, another registry, library or default value)', 1),
    (N'usageKind.methodologyPossibleRead', N'en', N'Possibly read by a methodology through a lookup column', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- METH:implicit-registry-use ── кінець секції ──
