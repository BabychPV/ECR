-- DOCUX:docscreen-fresh ── ru/kz: пакет A «екран документа: свіжість і навігація» (людина 29.11) — Issues під час перерахунку, порожня таблиця, ширина інспектора; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.calcPending', N'ru', N'Идёт пересчёт… замечания обновятся'),
    (N'inspector.issues.calcPending', N'kz', N'Қайта есептелуде… ескертпелер жаңартылады'),
    (N'inspector.issues.calcStale', N'ru', N'Расчёт устарел — замечания могут быть неактуальны'),
    (N'inspector.issues.calcStale', N'kz', N'Есеп ескірген — ескертпелер өзекті болмауы мүмкін'),
    (N'grid.noRowsYet', N'ru', N'Строк пока нет'),
    (N'grid.noRowsYet', N'kz', N'Әзірге жолдар жоқ'),
    (N'inspector.resize', N'ru', N'Ширина панели: перетащите или используйте ← →'),
    (N'inspector.resize', N'kz', N'Панель ені: сүйреңіз немесе ← → пайдаланыңыз'),
    (N'grid.toolbar.view', N'ru', N'Вид'),
    (N'grid.toolbar.view', N'kz', N'Көрініс'),
    (N'grid.toolbar.more', N'ru', N'Другие действия'),
    (N'grid.toolbar.more', N'kz', N'Басқа әрекеттер')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOCUX:docscreen-fresh ── кінець секції ──

-- DOCUX:docscreen-fresh ── en; ru/kz — порцією DOCUX:docscreen-fresh вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.calcPending', N'en', N'Recalculating… issues will update', 1),
    (N'inspector.issues.calcStale', N'en', N'Calculation is out of date — issues may be outdated', 1),
    (N'grid.noRowsYet', N'en', N'No rows yet', 1),
    (N'inspector.resize', N'en', N'Panel width: drag or use ← →', 1),
    (N'grid.toolbar.view', N'en', N'View', 1),
    (N'grid.toolbar.more', N'en', N'More actions', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOCUX:docscreen-fresh ── кінець секції ──

-- DOCUX:docscreen-fresh ── змінені тексти наявних ключів (бейдж таблиці тепер рахує пункти Issues, а не рядки): епілог оновлює, лише поки в базі старе значення ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'calculationIssues.badgeLabel', N'en', N'Rows without a calculation rule: {count}', N'Calculation issues: {count}'),
    (N'calculationIssues.badgeLabel', N'ru', N'Строки без правила расчёта: {count}', N'Проблемы расчёта: {count}'),
    (N'calculationIssues.badgeLabel', N'kz', N'Есептеу ережесі жоқ жолдар: {count}', N'Есеп мәселелері: {count}')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- DOCUX:docscreen-fresh ── кінець секції ──