-- LUXADM:admin-polish ── ru/kz: порожні сутності при наявному з'єднанні, тип газу; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'sources.entitiesEmpty', N'ru', N'Сущностей для сбора пока нет'),
    (N'sources.entitiesEmpty', N'kz', N'Жинайтын нысандар әзірге жоқ'),
    (N'sources.entitiesEmptyHint', N'ru', N'Подключение может служить и другим целям, например составу газа, — тогда у него нет сущностей сбора. Чтобы собирать данные, добавьте сущность к подключению.'),
    (N'sources.entitiesEmptyHint', N'kz', N'Қосылым басқа мақсаттарға да қызмет етуі мүмкін, мысалы газ құрамына, — онда оның жинау нысандары болмайды. Деректерді жинау үшін қосылымға нысан қосыңыз.'),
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
    (N'sources.entitiesEmpty', N'en', N'No entities to collect yet', 1),
    (N'sources.entitiesEmptyHint', N'en', N'A connection can also serve other purposes, for example gas composition, and then it has no collection entities. To collect data, add an entity to the connection.', 1),
    (N'gasComposition.gasType', N'en', N'Gas type', 1),
    (N'gasComposition.sweet', N'en', N'Sweet', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

-- LUXADM:admin-polish ── кінець секції ──
