-- GRID:required-kept -- ru/kz: a required cell cannot be cleared: which one, the saved value is kept, restore it (fx-clear-required-cell; kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.requiredKept.single', N'ru', N'Столбец «{column}» обязателен, строку «{row}» нельзя оставить без значения. Сохранённое значение не удалено. Верните его или введите новое.'),
    (N'grid.requiredKept.single', N'kz', N'«{column}» бағаны міндетті, «{row}» жолын мәнсіз қалдыруға болмайды. Сақталған мән жойылған жоқ. Оны қайтарыңыз немесе жаңасын енгізіңіз.'),
    (N'grid.requiredKept.several', N'ru', N'Обязательные ячейки нельзя оставить пустыми ({count}): {cells}. Сохранённые значения не удалены. Верните их или введите новые.'),
    (N'grid.requiredKept.several', N'kz', N'Міндетті ұяшықтарды бос қалдыруға болмайды ({count}): {cells}. Сақталған мәндер жойылған жоқ. Оларды қайтарыңыз немесе жаңасын енгізіңіз.'),
    (N'grid.requiredKept.restore', N'ru', N'Вернуть значение'),
    (N'grid.requiredKept.restore', N'kz', N'Мәнді қайтару'),
    (N'grid.requiredKept.restoreAll', N'ru', N'Вернуть значения ({count})'),
    (N'grid.requiredKept.restoreAll', N'kz', N'Мәндерді қайтару ({count})')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- GRID:required-kept -- end --

-- GRID:required-kept -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.requiredKept.single', N'en', N'Column “{column}” is required, so row “{row}” can’t be left without a value. The saved value was not removed. Restore it or type a new one.', 1),
    (N'grid.requiredKept.several', N'en', N'Required cells can’t be left empty ({count}): {cells}. The saved values were not removed. Restore them or type new ones.', 1),
    (N'grid.requiredKept.restore', N'en', N'Restore the value', 1),
    (N'grid.requiredKept.restoreAll', N'en', N'Restore the values ({count})', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- GRID:required-kept -- end --

-- GRID:required-kept -- changed texts: what Total adds; a database that is updated gets them only from here --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'grid.totalsCellHint', N'en', N'Sum of {count} filled cells in this column', N'Sum of {count} filled {count|cell|cells} of the ordinary rows in this column. Balance, group and note rows are not added.'),
    (N'grid.totalsCellHint', N'ru', N'Сумма заполненных ячеек этого столбца (ячеек: {count})', N'Сумма заполненных ячеек обычных строк этого столбца (ячеек: {count}). Строки баланса, групп и примечаний не прибавляются.'),
    (N'grid.totalsCellHint', N'kz', N'Осы бағандағы толтырылған {count} ұяшықтың қосындысы', N'Осы бағандағы қарапайым жолдардың толтырылған {count} ұяшығының қосындысы. Баланс, топ және ескертпе жолдары қосылмайды.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- GRID:required-kept -- end --
