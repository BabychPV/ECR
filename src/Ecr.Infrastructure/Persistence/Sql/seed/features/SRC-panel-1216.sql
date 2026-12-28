-- SRC:panel ── ux-sources-panel (людина 16.12): сторінка з'єднання на всю ширину ──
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