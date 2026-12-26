-- COLL:ui35registries ── ru/kz UI-35: перелік довідників зі шторкою; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'registries.list.subtitle', N'ru', N'Справочники, из которых ячейки, формулы и сопоставления берут значения: источники, вещества, топливо, лимиты.'),
    (N'registries.list.subtitle', N'kz', N'Ұяшықтар, формулалар мен сәйкестендірулер мән алатын анықтамалықтар: көздер, заттар, отын, лимиттер.'),
    (N'registries.list.stats', N'ru', N'Сводка по справочникам'),
    (N'registries.list.stats', N'kz', N'Анықтамалықтар бойынша жиынтық'),
    (N'registries.list.statAll', N'ru', N'справочников'),
    (N'registries.list.statAll', N'kz', N'анықтамалық'),
    (N'registries.list.statExternal', N'ru', N'синхронизируются из PI AF'),
    (N'registries.list.statExternal', N'kz', N'PI AF-тан синхрондалады'),
    (N'registries.list.registry', N'ru', N'Справочник'),
    (N'registries.list.registry', N'kz', N'Анықтамалық'),
    (N'registries.list.traits', N'ru', N'Свойства'),
    (N'registries.list.traits', N'kz', N'Қасиеттер'),
    (N'registries.list.source', N'ru', N'Ведущий источник'),
    (N'registries.list.source', N'kz', N'Негізгі көз'),
    (N'registries.list.sourceKind.Local', N'ru', N'Ведётся в ECR'),
    (N'registries.list.sourceKind.Local', N'kz', N'ECR-де жүргізіледі'),
    (N'registries.list.sourceKind.External', N'ru', N'Синхронизируется из PI AF'),
    (N'registries.list.sourceKind.External', N'kz', N'PI AF-тан синхрондалады'),
    (N'registries.list.sourceKind.Hybrid', N'ru', N'PI AF и ECR'),
    (N'registries.list.sourceKind.Hybrid', N'kz', N'PI AF және ECR'),
    (N'registries.list.usedIn', N'ru', N'В шаблонах'),
    (N'registries.list.usedIn', N'kz', N'Үлгілерде'),
    (N'registries.list.manage', N'ru', N'Записи и сроки действия'),
    (N'registries.list.manage', N'kz', N'Жазбалар және қолданылу мерзімі'),
    (N'registries.list.back', N'ru', N'Все справочники'),
    (N'registries.list.back', N'kz', N'Барлық анықтамалықтар'),
    (N'registries.list.searchPlaceholder', N'ru', N'Название или код справочника'),
    (N'registries.list.searchPlaceholder', N'kz', N'Анықтамалық атауы немесе коды'),
    (N'registries.list.noMatches', N'ru', N'Нет справочников, подходящих под эти фильтры.'),
    (N'registries.list.noMatches', N'kz', N'Бұл сүзгілерге сәйкес анықтамалық жоқ.'),
    (N'registries.list.entries', N'ru', N'Записи'),
    (N'registries.list.entries', N'kz', N'Жазбалар'),
    (N'registries.list.entriesHint', N'ru', N'Действующие сегодня; закрытые записи хранятся для старых документов.'),
    (N'registries.list.entriesHint', N'kz', N'Бүгін қолданыстағы; жабылған жазбалар ескі құжаттар үшін сақталады.'),
    (N'registries.list.usedInNone', N'ru', N'нет колонок и полей шапки'),
    (N'registries.list.usedInNone', N'kz', N'бағандар да, тақырып өрістері де жоқ'),
    (N'registries.list.usedInHint', N'ru', N'Колонки шаблонов, которые берут значения из этого справочника'),
    (N'registries.list.usedInHint', N'kz', N'Осы анықтамалықтан мән алатын үлгі бағандары'),
    (N'registries.list.usedInValue', N'ru', N'колонок: {columns} · шаблонов: {templates}'),
    (N'registries.list.usedInValue', N'kz', N'бағандар: {columns} · үлгілер: {templates}'),
    (N'registries.list.updated', N'ru', N'Записи изменены'),
    (N'registries.list.updated', N'kz', N'Жазбалар өзгертілді'),
    (N'registries.list.state', N'ru', N'Состояние'),
    (N'registries.list.state', N'kz', N'Күйі'),
    (N'registries.list.statEntries', N'ru', N'записей'),
    (N'registries.list.statEntries', N'kz', N'жазба'),
    (N'registries.list.statChanged', N'ru', N'изменены в этом месяце'),
    (N'registries.list.statChanged', N'kz', N'осы айда өзгертілген'),
    (N'registries.list.statUsedIn', N'ru', N'колонок шаблонов используют'),
    (N'registries.list.statUsedIn', N'kz', N'үлгі бағаны пайдаланады'),
    (N'registries.list.definition', N'ru', N'Описание'),
    (N'registries.list.definition', N'kz', N'Сипаттама'),
    (N'registries.list.definitionValue', N'ru', N'v{version} опубликована'),
    (N'registries.list.definitionValue', N'kz', N'v{version} жарияланған'),
    (N'registries.list.definitionDraft', N'ru', N'v{version} опубликована · есть черновик'),
    (N'registries.list.definitionDraft', N'kz', N'v{version} жарияланған · жоба бар'),
    (N'registries.list.draftTitle', N'ru', N'В описании есть неопубликованные изменения'),
    (N'registries.list.draftTitle', N'kz', N'Сипаттамада жарияланбаған өзгерістер бар'),
    (N'registries.list.draftText', N'ru', N'Записи работают по опубликованному описанию, пока черновик не опубликован.'),
    (N'registries.list.draftText', N'kz', N'Жоба жарияланғанша жазбалар жарияланған сипаттама бойынша жұмыс істейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:ui35registries ── кінець секції ──
-- COLL:ui35registries ── UI-35: перелік довідників зі смугою показників і шторкою; ru/kz — порцією COLL:ui35registries у блоці I18N нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'registries.list.subtitle', N'en', N'Reference lists that cells, formulas and mappings pick values from: sources, substances, fuels, limits.', 1),
    (N'registries.list.stats', N'en', N'Registry summary', 1),
    (N'registries.list.statAll', N'en', N'registries', 1),
    (N'registries.list.statExternal', N'en', N'synced from PI AF', 1),
    (N'registries.list.registry', N'en', N'Registry', 1),
    (N'registries.list.traits', N'en', N'Properties', 1),
    (N'registries.list.source', N'en', N'Master source', 1),
    (N'registries.list.sourceKind.Local', N'en', N'Kept in ECR', 1),
    (N'registries.list.sourceKind.External', N'en', N'Synced from PI AF', 1),
    (N'registries.list.sourceKind.Hybrid', N'en', N'PI AF and ECR', 1),
    (N'registries.list.usedIn', N'en', N'In templates', 1),
    (N'registries.list.manage', N'en', N'Entries and validity', 1),
    (N'registries.list.back', N'en', N'All registries', 1),
    (N'registries.list.searchPlaceholder', N'en', N'Registry name or code', 1),
    (N'registries.list.noMatches', N'en', N'No registries match these filters.', 1),
    (N'registries.list.entries', N'en', N'Entries', 1),
    (N'registries.list.entriesHint', N'en', N'Valid today; closed entries are kept for old documents.', 1),
    (N'registries.list.usedInNone', N'en', N'no columns or header fields', 1),
    (N'registries.list.usedInHint', N'en', N'Template columns that pick values from this registry', 1),
    (N'registries.list.usedInValue', N'en', N'columns: {columns} · templates: {templates}', 1),
    (N'registries.list.updated', N'en', N'Entries changed', 1),
    (N'registries.list.state', N'en', N'State', 1),
    (N'registries.list.statEntries', N'en', N'entries', 1),
    (N'registries.list.statChanged', N'en', N'changed this month', 1),
    (N'registries.list.statUsedIn', N'en', N'template columns use them', 1),
    (N'registries.list.definition', N'en', N'Definition', 1),
    (N'registries.list.definitionValue', N'en', N'v{version} published', 1),
    (N'registries.list.definitionDraft', N'en', N'v{version} published · draft in progress', 1),
    (N'registries.list.draftTitle', N'en', N'The definition has unpublished changes', 1),
    (N'registries.list.draftText', N'en', N'Entries keep working with the published definition until the draft is published.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:ui35registries ── кінець секції ──
-- COLL:ui35registries -- F84: the drawer and the list say what each number counts (template columns against references of every kind).
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'registries.list.usedIn', N'en', N'Used in', N'In templates'),
    (N'registries.list.usedIn', N'ru', N'Где используется', N'В шаблонах'),
    (N'registries.list.usedIn', N'kz', N'Қайда қолданылады', N'Үлгілерде'),
    (N'registries.usageTotal', N'en', N'{total} references', N'References of all kinds: {total}'),
    (N'registries.usageTotal', N'en', N'{total} references of all kinds', N'References of all kinds: {total}'), -- F177: it said "1 references"
    (N'registries.usageTotal', N'ru', N'Ссылок: {total}', N'Ссылок всех видов: {total}'),
    (N'registries.usageTotal', N'kz', N'Сілтемелер: {total}', N'Барлық түрдегі сілтемелер: {total}')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
