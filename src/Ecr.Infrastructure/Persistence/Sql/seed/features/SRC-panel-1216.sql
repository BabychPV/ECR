-- SRC:panel ── ux-sources-panel (людина 16.12): сторінка з'єднання на всю ширину; колонка «Feeds» (розрахунок, що читає сутність) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'sources.panel.colFeeds', N'en', N'Feeds', 1),
    (N'sources.panel.colFeedsHint', N'en', N'The external calculation that reads this entity, and its methodology. The link opens the calculation card.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'sources.panel.colFeeds', N'ru', N'Питает расчёт'),
    (N'sources.panel.colFeeds', N'kz', N'Есепті толтырады'),
    (N'sources.panel.colFeedsHint', N'ru', N'Внешний расчёт, который читает эту сущность, и его методология. Ссылка открывает карточку расчёта.'),
    (N'sources.panel.colFeedsHint', N'kz', N'Осы нысанды оқитын сыртқы есеп және оның әдістемесі. Сілтеме есеп карточкасын ашады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- SRC:panel ── змінені тексти наявних ключів (нове значення стоїть і в джерелі MERGE, PIFLOW-catalog.sql; епілог оновлює, лише поки в базі старе) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'piflow.colWhatHint', N'en',
     N'The PI AF object this entity reads: kind and name with its owner; below, the path in PI.',
     N'The PI AF object this entity reads: kind, name and code. The path in PI is in the tooltip of the name; the name opens the entity page (PI → attributes → registry → calculation).'),
    (N'piflow.colWhatHint', N'ru',
     N'Объект PI AF, который читает эта сущность: вид и имя с владельцем; ниже — путь в PI.',
     N'Объект PI AF, который читает эта сущность: вид, имя и код. Путь в PI — в подсказке имени; имя открывает страницу сущности (PI → атрибуты → справочник → расчёт).'),
    (N'piflow.colWhatHint', N'kz',
     N'Осы нысан оқитын PI AF объектісі: түрі және иесімен атауы; төменде — PI ішіндегі жолы.',
     N'Осы нысан оқитын PI AF объектісі: түрі, атауы және коды. PI ішіндегі жолы — атаудың кеңесінде; атау нысан бетін ашады (PI → атрибуттар → анықтамалық → есеп).')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- SRC:panel ── кінець секції ──