-- UI:screen-findings -- a tester's pass over the screens: list columns are copied and pasted by their names.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.copyNamesLoading', N'en', N'Reading the names to copy… Press Esc to stop.', 1),
    (N'grid.copyNamesMissing', N'en', N'Nothing was copied: the names in the column “{column}” are not loaded yet. Wait until the column shows them and copy again. If they do not appear, reload the page or select the other columns only.', 1),
    (N'grid.pasteEntryAmbiguous', N'en', N'“{value}” fits several entries of this list ({count}), so it is not clear which one is meant. Paste one of these instead: {options} - or choose the entry in the list of the cell.', 1),
    (N'grid.pasteEntryUnknown', N'en', N'This list has no entry with the code or the name “{value}”. Check the value, or choose the entry in the list of the cell.', 1),
    (N'grid.pasteListNotLoaded', N'en', N'The list of this column is not loaded yet, so “{value}” cannot be looked up in it. Wait until the column shows its names and paste again. If they do not appear, reload the page.', 1),
    (N'grid.rejectedEntryHint', N'en', N'Nothing from this paste was saved. A cell of a list column takes one entry of its list, and for the cells below it could not be found.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.copyNamesLoading', N'ru', N'Загружаются названия для копирования… Нажмите Esc, чтобы остановить.'),
    (N'grid.copyNamesLoading', N'kz', N'Көшіруге арналған атаулар жүктелуде… Тоқтату үшін Esc басыңыз.'),
    (N'grid.copyNamesMissing', N'ru', N'Ничего не скопировано: названия в столбце «{column}» ещё не загружены. Дождитесь, пока они появятся в столбце, и скопируйте ещё раз. Если они не появляются, обновите страницу или выделите только другие столбцы.'),
    (N'grid.copyNamesMissing', N'kz', N'Ештеңе көшірілмеді: «{column}» бағанындағы атаулар әлі жүктелмеген. Олар бағанда пайда болғанша күтіп, қайта көшіріңіз. Пайда болмаса, бетті жаңартыңыз немесе тек басқа бағандарды таңдаңыз.'),
    (N'grid.pasteEntryAmbiguous', N'ru', N'Значению «{value}» соответствует несколько записей этого списка ({count}), поэтому неясно, какая нужна. Вставьте вместо него одно из этих: {options} - или выберите запись в списке ячейки.'),
    (N'grid.pasteEntryAmbiguous', N'kz', N'«{value}» мәніне осы тізімнің бірнеше жазбасы сәйкес келеді ({count}), сондықтан қайсысы керек екені белгісіз. Оның орнына мыналардың бірін қойыңыз: {options} - немесе жазбаны ұяшықтың тізімінен таңдаңыз.'),
    (N'grid.pasteEntryUnknown', N'ru', N'В этом списке нет записи с кодом или названием «{value}». Проверьте значение или выберите запись в списке ячейки.'),
    (N'grid.pasteEntryUnknown', N'kz', N'Бұл тізімде коды немесе атауы «{value}» болатын жазба жоқ. Мәнді тексеріңіз немесе жазбаны ұяшықтың тізімінен таңдаңыз.'),
    (N'grid.pasteListNotLoaded', N'ru', N'Список этого столбца ещё не загружен, поэтому найти в нём «{value}» нельзя. Дождитесь, пока в столбце появятся названия, и вставьте ещё раз. Если они не появляются, обновите страницу.'),
    (N'grid.pasteListNotLoaded', N'kz', N'Бұл бағанның тізімі әлі жүктелмеген, сондықтан одан «{value}» мәнін табу мүмкін емес. Бағанда атаулар пайда болғанша күтіп, қайта қойыңыз. Пайда болмаса, бетті жаңартыңыз.'),
    (N'grid.rejectedEntryHint', N'ru', N'Из этой вставки ничего не сохранено. В ячейку столбца со списком записывается одна запись списка, а для ячеек ниже её найти не удалось.'),
    (N'grid.rejectedEntryHint', N'kz', N'Осы қоюдан ештеңе сақталмады. Тізімі бар баған ұяшығына тізімнің бір жазбасы жазылады, ал төмендегі ұяшықтар үшін ол табылмады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- The scope of the colour tools stood in the toolbar without the word colour, so "Whole column" was read as a selection of the column.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'grid.cellColor.scope.selection', N'en', N'Selection', N'Colour: selection'),
    (N'grid.cellColor.scope.selection', N'ru', N'Выделение', N'Цвет: выделение'),
    (N'grid.cellColor.scope.selection', N'kz', N'Белгіленген', N'Түс: белгіленген'),
    (N'grid.cellColor.scope.row', N'en', N'Whole row', N'Colour: whole row'),
    (N'grid.cellColor.scope.row', N'ru', N'Вся строка', N'Цвет: вся строка'),
    (N'grid.cellColor.scope.row', N'kz', N'Бүкіл жол', N'Түс: бүкіл жол'),
    (N'grid.cellColor.scope.column', N'en', N'Whole column', N'Colour: whole column'),
    (N'grid.cellColor.scope.column', N'ru', N'Весь столбец', N'Цвет: весь столбец'),
    (N'grid.cellColor.scope.column', N'kz', N'Бүкіл баған', N'Түс: бүкіл баған'),
    (N'grid.cellColor.scope.table', N'en', N'Whole table', N'Colour: whole table'),
    (N'grid.cellColor.scope.table', N'ru', N'Вся таблица', N'Цвет: вся таблица'),
    (N'grid.cellColor.scope.table', N'kz', N'Бүкіл кесте', N'Түс: бүкіл кесте')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO

-- "Rejected" on a month that is called "Returned"; "1 rows".
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'document.banner.rejectedBy', N'en', N'Rejected {date} by {name}', N'Returned for corrections {date} by {name}'),
    (N'document.banner.rejectedBy', N'ru', N'Отклонено {date}, {name}', N'Возвращено на доработку {date}, {name}'),
    (N'document.banner.rejectedBy', N'kz', N'{date} қабылданбады, {name}', N'{date} түзетуге қайтарылды, {name}'),
    (N'permits.page.totals.rows', N'en', N'{count} rows', N'Rows: {count}'),
    (N'permits.page.table.note', N'en', N'{name} has {columns} columns and {rows} rows. Click a row to edit it.', N'{name}: columns {columns}, rows {rows}. Click a row to edit it.'),
    (N'permits.page.table.sumAll', N'en', N'Sum of all {count} rows', N'Sum of all rows: {count}'),
    (N'permits.page.paste.summary', N'en', N'{rows} rows can be added to {table}; {bad} need fixing before anything is added.', N'Rows that can be added to {table}: {rows}. To be fixed before anything is added: {bad}.'),
    (N'permits.page.paste.add', N'en', N'Add {count} rows', N'Add rows: {count}'),
    (N'permits.page.paste.done', N'en', N'{count} rows added', N'Rows added: {count}'),
    (N'permits.air.import.replace.counts', N'en', N'{parents} NAE · {rows} rows', N'{parents} NAE · rows: {rows}'),
    (N'permits.air.import.replace.owner', N'en', N'{label}: {parents} NAE · {rows} rows', N'{label}: {parents} NAE · rows: {rows}'),
    (N'permits.sheetBinding.doc.kept', N'en', N'{count} rows are no longer in the permit and were kept: {keys}.', N'Rows no longer in the permit, kept here: {count} ({keys}).')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
