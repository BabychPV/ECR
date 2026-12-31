-- RDS:bulk-columns ── en: масові дії над колонками набору звіту (вибір прапорцями, видалення, переміщення, скасування) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'reportDatasets.matrix.selectColumn',        N'en', N'Select column {column}', 1),
    (N'reportDatasets.matrix.selectAllColumns',    N'en', N'Select all columns', 1),
    (N'reportDatasets.matrix.selectAll',           N'en', N'Select all', 1),
    (N'reportDatasets.matrix.clearSelection',      N'en', N'Clear selection', 1),
    (N'reportDatasets.matrix.checkedCount',        N'en', N'Columns selected: {count} of {total}', 1),
    (N'reportDatasets.matrix.checkedNone',         N'en', N'Tick columns to remove or move them together. Shift + click ticks a range.', 1),
    (N'reportDatasets.matrix.bulkBar',             N'en', N'Actions on selected columns', 1),
    (N'reportDatasets.matrix.bulkToStart',         N'en', N'To top', 1),
    (N'reportDatasets.matrix.bulkUp',              N'en', N'Move up', 1),
    (N'reportDatasets.matrix.bulkDown',            N'en', N'Move down', 1),
    (N'reportDatasets.matrix.bulkToEnd',           N'en', N'To bottom', 1),
    (N'reportDatasets.matrix.bulkRemove',          N'en', N'Remove selected ({count})', 1),
    (N'reportDatasets.matrix.bulkRemoveTitle',     N'en', N'Remove {count} {count|column|columns}?', 1),
    (N'reportDatasets.matrix.bulkRemoveText',      N'en', N'The selected columns and their mappings in every source will be removed from the draft.', 1),
    (N'reportDatasets.matrix.bulkRemoveNote',      N'en', N'Nothing is saved until you press Save. Right after the removal you can undo it.', 1),
    (N'reportDatasets.matrix.bulkRemoveVerb',      N'en', N'Remove {count} {count|column|columns}', 1),
    (N'reportDatasets.matrix.removedNotice',       N'en', N'Columns removed: {count}.', 1),
    (N'reportDatasets.matrix.undo',                N'en', N'Undo', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:bulk-columns ── кінець секції ──
-- RDS:bulk-columns ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'reportDatasets.matrix.selectColumn',        N'ru', N'Выбрать колонку {column}'),
    (N'reportDatasets.matrix.selectColumn',        N'kz', N'{column} бағанын таңдау'),
    (N'reportDatasets.matrix.selectAllColumns',    N'ru', N'Выбрать все колонки'),
    (N'reportDatasets.matrix.selectAllColumns',    N'kz', N'Барлық бағанды таңдау'),
    (N'reportDatasets.matrix.selectAll',           N'ru', N'Выбрать все'),
    (N'reportDatasets.matrix.selectAll',           N'kz', N'Барлығын таңдау'),
    (N'reportDatasets.matrix.clearSelection',      N'ru', N'Снять выбор'),
    (N'reportDatasets.matrix.clearSelection',      N'kz', N'Таңдауды алу'),
    (N'reportDatasets.matrix.checkedCount',        N'ru', N'Выбрано колонок: {count} из {total}'),
    (N'reportDatasets.matrix.checkedCount',        N'kz', N'Таңдалған бағандар: {count} / {total}'),
    (N'reportDatasets.matrix.checkedNone',         N'ru', N'Отметьте колонки, чтобы удалить или переместить их вместе. Shift + щелчок отмечает диапазон.'),
    (N'reportDatasets.matrix.checkedNone',         N'kz', N'Бағандарды бірге жою немесе жылжыту үшін белгілеңіз. Shift + шерту аралықты белгілейді.'),
    (N'reportDatasets.matrix.bulkBar',             N'ru', N'Действия над выбранными колонками'),
    (N'reportDatasets.matrix.bulkBar',             N'kz', N'Таңдалған бағандарға әрекеттер'),
    (N'reportDatasets.matrix.bulkToStart',         N'ru', N'В начало'),
    (N'reportDatasets.matrix.bulkToStart',         N'kz', N'Басына'),
    (N'reportDatasets.matrix.bulkUp',              N'ru', N'Выше'),
    (N'reportDatasets.matrix.bulkUp',              N'kz', N'Жоғары'),
    (N'reportDatasets.matrix.bulkDown',            N'ru', N'Ниже'),
    (N'reportDatasets.matrix.bulkDown',            N'kz', N'Төмен'),
    (N'reportDatasets.matrix.bulkToEnd',           N'ru', N'В конец'),
    (N'reportDatasets.matrix.bulkToEnd',           N'kz', N'Соңына'),
    (N'reportDatasets.matrix.bulkRemove',          N'ru', N'Удалить выбранные ({count})'),
    (N'reportDatasets.matrix.bulkRemove',          N'kz', N'Таңдалғандарды жою ({count})'),
    (N'reportDatasets.matrix.bulkRemoveTitle',     N'ru', N'Удалить колонки ({count})?'),
    (N'reportDatasets.matrix.bulkRemoveTitle',     N'kz', N'Бағандарды жою ({count})?'),
    (N'reportDatasets.matrix.bulkRemoveText',      N'ru', N'Выбранные колонки и их соответствия во всех источниках будут удалены из черновика.'),
    (N'reportDatasets.matrix.bulkRemoveText',      N'kz', N'Таңдалған бағандар мен олардың барлық көздердегі сәйкестіктері жобадан жойылады.'),
    (N'reportDatasets.matrix.bulkRemoveNote',      N'ru', N'Пока вы не нажмёте «Сохранить», ничего не сохраняется. Сразу после удаления его можно отменить.'),
    (N'reportDatasets.matrix.bulkRemoveNote',      N'kz', N'«Сақтау» батырмасын баспайынша ештеңе сақталмайды. Жойған бойда оны болдырмауға болады.'),
    (N'reportDatasets.matrix.bulkRemoveVerb',      N'ru', N'Удалить колонки ({count})'),
    (N'reportDatasets.matrix.bulkRemoveVerb',      N'kz', N'Бағандарды жою ({count})'),
    (N'reportDatasets.matrix.removedNotice',       N'ru', N'Удалено колонок: {count}.'),
    (N'reportDatasets.matrix.removedNotice',       N'kz', N'Жойылған бағандар: {count}.'),
    (N'reportDatasets.matrix.undo',                N'ru', N'Отменить'),
    (N'reportDatasets.matrix.undo',                N'kz', N'Болдырмау')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RDS:bulk-columns ── кінець секції ──
