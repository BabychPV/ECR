-- LUXADM:admin-polish ── ru/kz: порожні сутності при наявному з'єднанні, тип газу; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'gasComposition.gasType', N'ru', N'Тип газа'),
    (N'gasComposition.gasType', N'kz', N'Газ түрі'),
    (N'gasComposition.sweet', N'ru', N'Сладкий'),
    (N'gasComposition.sweet', N'kz', N'Қышқылсыз')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'gasComposition.gasType', N'en', N'Gas type', 1),
    (N'gasComposition.sweet', N'en', N'Sweet', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

-- LUXADM:admin-polish ── кінець секції ──
