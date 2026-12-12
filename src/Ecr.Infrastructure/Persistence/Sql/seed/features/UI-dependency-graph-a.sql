-- UI:dependency-graph-a ── ru/kz P-1208-DEPGRAPH-A: схема «Граф залежностей» за рівнями (макет A); власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'dependencyGraph.level.calculatedFirst', N'ru', N'считаются первыми'),
    (N'dependencyGraph.level.calculatedFirst', N'kz', N'бірінші есептеледі'),
    (N'dependencyGraph.level.after', N'ru', N'после уровня {level}'),
    (N'dependencyGraph.level.after', N'kz', N'{level}-деңгейден кейін'),
    (N'dependencyGraph.pill.source', N'ru', N'Источник'),
    (N'dependencyGraph.pill.source', N'kz', N'Дереккөз'),
    (N'dependencyGraph.pill.autoRecalcOn', N'ru', N'Автопересчёт'),
    (N'dependencyGraph.pill.autoRecalcOn', N'kz', N'Автоқайта есептеу'),
    (N'dependencyGraph.pill.autoRecalcOff', N'ru', N'Без автопересчёта'),
    (N'dependencyGraph.pill.autoRecalcOff', N'kz', N'Автоқайта есептеусіз'),
    (N'dependencyGraph.pill.formulas', N'ru', N'формулы'),
    (N'dependencyGraph.pill.formulas', N'kz', N'формулалар'),
    (N'dependencyGraph.pill.methodologies', N'ru', N'методологии'),
    (N'dependencyGraph.pill.methodologies', N'kz', N'әдістемелер'),
    (N'dependencyGraph.search.label', N'ru', N'Найти шаблон'),
    (N'dependencyGraph.search.label', N'kz', N'Шаблонды табу'),
    (N'dependencyGraph.search.placeholder', N'ru', N'Название или код'),
    (N'dependencyGraph.search.placeholder', N'kz', N'Атауы немесе коды'),
    (N'dependencyGraph.search.found', N'ru', N'Найдено: {count}'),
    (N'dependencyGraph.search.found', N'kz', N'Табылды: {count}'),
    (N'dependencyGraph.search.none', N'ru', N'Ничего не найдено'),
    (N'dependencyGraph.search.none', N'kz', N'Ештеңе табылмады'),
    (N'dependencyGraph.onlyLinked', N'ru', N'Только со связями'),
    (N'dependencyGraph.onlyLinked', N'kz', N'Тек байланыстары барлар'),
    (N'dependencyGraph.unlinked.title', N'ru', N'Без связей ({count})'),
    (N'dependencyGraph.unlinked.title', N'kz', N'Байланыссыз ({count})'),
    (N'dependencyGraph.unlinked.hint', N'ru', N'Не читают данных других документов, и их данные никто не читает.'),
    (N'dependencyGraph.unlinked.hint', N'kz', N'Басқа құжаттардың деректерін оқымайды және олардың деректерін ешкім оқымайды.'),
    (N'dependencyGraph.textList.title', N'ru', N'Связи текстом'),
    (N'dependencyGraph.textList.title', N'kz', N'Байланыстар мәтінмен'),
    (N'dependencyGraph.textList.item', N'ru', N'{source} → {consumer}: {how}'),
    (N'dependencyGraph.textList.item', N'kz', N'{source} → {consumer}: {how}'),
    (N'dependencyGraph.details.close', N'ru', N'Закрыть подробности'),
    (N'dependencyGraph.details.close', N'kz', N'Толығырақты жабу'),
    (N'dependencyGraph.link.title', N'ru', N'{source} → {consumer}'),
    (N'dependencyGraph.link.title', N'kz', N'{source} → {consumer}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- UI:dependency-graph-a ── кінець секції ──

-- UI:dependency-graph-a ── en: схема «Граф залежностей» за рівнями (макет A); ru/kz — порцією UI:dependency-graph-a вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'dependencyGraph.level.calculatedFirst', N'en', N'calculated first', 1),
    (N'dependencyGraph.level.after', N'en', N'after level {level}', 1),
    (N'dependencyGraph.pill.source', N'en', N'Source', 1),
    (N'dependencyGraph.pill.autoRecalcOn', N'en', N'Auto-recalculation', 1),
    (N'dependencyGraph.pill.autoRecalcOff', N'en', N'No auto-recalculation', 1),
    (N'dependencyGraph.pill.formulas', N'en', N'formulas', 1),
    (N'dependencyGraph.pill.methodologies', N'en', N'methodologies', 1),
    (N'dependencyGraph.search.label', N'en', N'Find a template', 1),
    (N'dependencyGraph.search.placeholder', N'en', N'Name or code', 1),
    (N'dependencyGraph.search.found', N'en', N'Found: {count}', 1),
    (N'dependencyGraph.search.none', N'en', N'Nothing found', 1),
    (N'dependencyGraph.onlyLinked', N'en', N'Only with links', 1),
    (N'dependencyGraph.unlinked.title', N'en', N'Without links ({count})', 1),
    (N'dependencyGraph.unlinked.hint', N'en', N'They read no data of other documents, and nobody reads their data.', 1),
    (N'dependencyGraph.textList.title', N'en', N'Links as text', 1),
    (N'dependencyGraph.textList.item', N'en', N'{source} → {consumer}: {how}', 1),
    (N'dependencyGraph.details.close', N'en', N'Close details', 1),
    (N'dependencyGraph.link.title', N'en', N'{source} → {consumer}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- UI:dependency-graph-a ── кінець секції ──

-- UI:dependency-graph-a ── змінені тексти наявних ключів (нове значення стоїть і в джерелі MERGE, ADMPOL-admin-polish.sql; епілог оновлює, лише поки в базі старе) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'dependencyGraph.noLinksPage', N'en',
     N'No document reads data from another document yet, so there is nothing to connect: every template is listed on level 1.',
     N'No document reads data from another document yet, so there is nothing to connect: every template is in the “Without links” group.'),
    (N'dependencyGraph.noLinksPage', N'ru',
     N'Пока ни один документ не читает данные другого документа, связывать нечего: все шаблоны стоят на уровне 1.',
     N'Пока ни один документ не читает данные другого документа, связывать нечего: все шаблоны — в группе «Без связей».'),
    (N'dependencyGraph.noLinksPage', N'kz',
     N'Әзірге ешбір құжат басқа құжаттың деректерін оқымайды, байланыстыратын ештеңе жоқ: барлық үлгілер 1-деңгейде тұр.',
     N'Әзірге ешбір құжат басқа құжаттың деректерін оқымайды, байланыстыратын ештеңе жоқ: барлық үлгілер «Байланыссыз» тобында.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- UI:dependency-graph-a ── кінець секції ──
