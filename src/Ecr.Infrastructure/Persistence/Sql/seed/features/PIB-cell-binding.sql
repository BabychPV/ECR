-- PIB:cell-binding ── ru/kz: D-603 — вікно комірки, прив'язаної до PI (CellWindowSpec); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0422.cellWindow.partOutOfRange', N'ru', N'Граница окна ячейки: «{field}» = {value}, допустимо {min}…{max}.'),
    (N'err.ECR-INT-0422.cellWindow.partOutOfRange', N'kz', N'Ұяшық терезесінің шегі: «{field}» = {value}, рұқсат етілгені {min}…{max}.'),
    (N'err.ECR-INT-0409.mappingHasCellBindings', N'ru', N'Сопоставление поля «{sourceField}» питает {bindings} привязок ячеек к PI: сначала снимите их.'),
    (N'err.ECR-INT-0409.mappingHasCellBindings', N'kz', N'«{sourceField}» өрісінің сәйкестендіруі ұяшықтардың PI-ге {bindings} байланысын қоректендіреді: алдымен оларды алып тастаңыз.'),
    (N'err.ECR-INT-0422.cellWindow.lengthOutOfRange', N'ru', N'Окно ячейки для месяца {month}.{year} должно быть длиннее нуля и не длиннее {maxDays} суток (получилось {from} — {to}).'),
    (N'err.ECR-INT-0422.cellWindow.lengthOutOfRange', N'kz', N'{month}.{year} айына ұяшық терезесі нөлден ұзын және {maxDays} тәуліктен аспауы тиіс (шыққаны {from} — {to}).')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding ── кінець секції ──
-- PIB:cell-binding ── D-603: відмови вікна комірки; ru/kz — порцією PIB:cell-binding вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0422.cellWindow.partOutOfRange', N'en', N'Cell window bound: "{field}" = {value}, allowed {min}…{max}.', 1),
    (N'err.ECR-INT-0422.cellWindow.lengthOutOfRange', N'en', N'The cell window for month {month}.{year} must be longer than zero and at most {maxDays} days (got {from} — {to}).', 1),
    (N'err.ECR-INT-0409.mappingHasCellBindings', N'en', N'The mapping of field "{sourceField}" feeds {bindings} cell bindings to PI: remove them first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding ── кінець секції ──
-- PIB:cell-binding ── ru/kz: D-603 крок 3 — API прив'язок комірки до PI (відмови, журнал) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0409.bindingTargetIsFormula', N'ru', N'Столбец «{column}» вычисляется формулой: его значение нельзя привязать к PI.'),
    (N'err.ECR-INT-0409.bindingTargetIsFormula', N'kz', N'«{column}» бағаны формуламен есептеледі: оның мәнін PI-ге байланыстыруға болмайды.'),
    (N'err.ECR-INT-0409.bindingTargetHasLegacyMap', N'ru', N'Столбец «{column}», строку «{rowKey}» уже заполняет сопоставление поля источника, а ячейка берёт число только из одного места. Сопоставление, которое ещё не принесло данных, можно удалить; если данные есть, переведите его на привязку и удалите привязку. Или выберите другую ячейку.'),
    (N'err.ECR-INT-0409.bindingTargetHasLegacyMap', N'kz', N'«{column}» бағаны, «{rowKey}» жолын дереккөз өрісінің сәйкестендіруі толтырып тұр, ал ұяшық санды тек бір жерден алады. Әлі дерек әкелмеген сәйкестендіруді жоюға болады; дерек болса, оны байланысқа ауыстырып, байланысты жойыңыз. Немесе басқа ұяшықты таңдаңыз.'),
    (N'err.ECR-INT-0409.bindingCellTaken', N'ru', N'Ячейка «{column}» строки «{rowKey}» уже привязана к PI.'),
    (N'err.ECR-INT-0409.bindingCellTaken', N'kz', N'«{rowKey}» жолының «{column}» ұяшығы PI-ге байланыстырылып қойылған.'),
    (N'err.ECR-INT-0409.cellBindingConcurrency', N'ru', N'Привязку ячейки изменили после того, как вы её открыли. Обновите и повторите.'),
    (N'err.ECR-INT-0409.cellBindingConcurrency', N'kz', N'Ұяшық байланысын сіз ашқаннан кейін өзгертті. Жаңартып, қайталаңыз.'),
    (N'err.ECR-INT-0422.bindingNotMonthColumn', N'ru', N'Столбец «{column}» не привязан: у него нет месяца, а в этой таблице тег PI даёт одно число за месяц. Привяжите месячный столбец (M1..M12) или введите число вручную.'),
    (N'err.ECR-INT-0422.bindingNotMonthColumn', N'kz', N'«{column}» бағаны байланыстырылмады: оның айы жоқ, ал бұл кестеде PI тегі айына бір сан береді. Айлық бағанды (M1..M12) байланыстырыңыз немесе санды қолмен енгізіңіз.'),
    (N'err.ECR-INT-0422.bindingTargetNotNumeric', N'ru', N'Столбец «{column}» не числовой: значение PI записывается только в числовой столбец.'),
    (N'err.ECR-INT-0422.bindingTargetNotNumeric', N'kz', N'«{column}» бағаны сандық емес: PI мәні тек сандық бағанға жазылады.'),
    (N'err.ECR-INT-0422.bindingColumnsNotOneTable', N'ru', N'Привязка строки — столбцы одной таблицы.'),
    (N'err.ECR-INT-0422.bindingColumnsNotOneTable', N'kz', N'Жол байланысы — бір кестенің бағандары.'),
    (N'err.ECR-INT-0422.bindingRowNotFound', N'ru', N'Строки «{rowKey}» нет в шаблоне таблицы.'),
    (N'err.ECR-INT-0422.bindingRowNotFound', N'kz', N'Кесте үлгісінде «{rowKey}» жолы жоқ.'),
    (N'err.ECR-INT-0404.cellBinding', N'ru', N'Привязка ячейки не найдена или снята.'),
    (N'err.ECR-INT-0404.cellBinding', N'kz', N'Ұяшық байланысы табылмады немесе алынып тасталды.'),
    (N'err.ECR-INT-0405.table', N'ru', N'Таблица не найдена или удалена.'),
    (N'err.ECR-INT-0405.table', N'kz', N'Кесте табылмады немесе жойылды.'),
    (N'err.ECR-REQ-0422.cellBindingRequestInvalid', N'ru', N'Нужны ключ строки (до 100 знаков), поле источника (до 200), известная свёртка и от 1 до {maxColumns} разных столбцов.'),
    (N'err.ECR-REQ-0422.cellBindingRequestInvalid', N'kz', N'Жол кілті (100 таңбаға дейін), дереккөз өрісі (200-ге дейін), белгілі жинақтау және 1-ден {maxColumns}-ге дейін әртүрлі баған қажет.'),
    (N'err.ECR-REQ-0422.cellWindowPreviewYear', N'ru', N'Год предпросмотра окна — {min}…{max}.'),
    (N'err.ECR-REQ-0422.cellWindowPreviewYear', N'kz', N'Терезені алдын ала қарау жылы — {min}…{max}.'),
    (N'integrationAudit.cellBindingCreated', N'ru', N'Ячейка «{column}» строки «{row}» привязана к полю PI «{field}».'),
    (N'integrationAudit.cellBindingCreated', N'kz', N'«{row}» жолының «{column}» ұяшығы «{field}» PI өрісіне байланыстырылды.'),
    (N'integrationAudit.cellBindingChanged', N'ru', N'Привязка ячейки «{column}» строки «{row}» к PI изменена.'),
    (N'integrationAudit.cellBindingChanged', N'kz', N'«{row}» жолының «{column}» ұяшығының PI-ге байланысы өзгертілді.'),
    (N'integrationAudit.cellBindingRemoved', N'ru', N'Привязка ячейки «{column}» строки «{row}» к PI снята; собранные значения сохранены.'),
    (N'integrationAudit.cellBindingRemoved', N'kz', N'«{row}» жолының «{column}» ұяшығының PI-ге байланысы алынды; жиналған мәндер сақталды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding ── кінець секції ──
-- PIB:cell-binding ── en: D-603 крок 3 — API прив'язок комірки до PI; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0409.bindingTargetIsFormula', N'en', N'The column "{column}" is calculated by a formula: its value cannot be bound to PI.', 1),
    (N'err.ECR-INT-0409.bindingTargetHasLegacyMap', N'en', N'Column "{column}", row "{rowKey}" is already filled by a mapping of a source field, and one cell takes its number from one place. A mapping that has brought no data yet can be deleted; if it has, convert it to a binding and remove the binding. Or choose another cell.', 1),
    (N'err.ECR-INT-0409.bindingCellTaken', N'en', N'The cell "{column}" of row "{rowKey}" is already bound to PI.', 1),
    (N'err.ECR-INT-0409.cellBindingConcurrency', N'en', N'The cell binding was changed after you opened it. Reload and try again.', 1),
    (N'err.ECR-INT-0422.bindingNotMonthColumn', N'en', N'The column "{column}" was not bound: it has no month, and in this table a PI tag gives one number per month. Bind a month column (M1..M12) or enter the number by hand.', 1),
    (N'err.ECR-INT-0422.bindingTargetNotNumeric', N'en', N'The column "{column}" is not numeric: a PI value goes only into a numeric column.', 1),
    (N'err.ECR-INT-0422.bindingColumnsNotOneTable', N'en', N'A row binding takes columns of one table.', 1),
    (N'err.ECR-INT-0422.bindingRowNotFound', N'en', N'The row "{rowKey}" is not in the table template.', 1),
    (N'err.ECR-INT-0404.cellBinding', N'en', N'The cell binding was not found or has been removed.', 1),
    (N'err.ECR-INT-0405.table', N'en', N'The table was not found or has been deleted.', 1),
    (N'err.ECR-REQ-0422.cellBindingRequestInvalid', N'en', N'A row key (up to 100 characters), a source field (up to 200), a known aggregation and 1 to {maxColumns} distinct columns are required.', 1),
    (N'err.ECR-REQ-0422.cellWindowPreviewYear', N'en', N'The preview year must be {min}…{max}.', 1),
    (N'integrationAudit.cellBindingCreated', N'en', N'Cell "{column}" of row "{row}" bound to PI field "{field}".', 1),
    (N'integrationAudit.cellBindingChanged', N'en', N'Binding of cell "{column}" of row "{row}" to PI changed.', 1),
    (N'integrationAudit.cellBindingRemoved', N'en', N'Binding of cell "{column}" of row "{row}" to PI removed; collected values are kept.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding ── кінець секції ──
-- PIB:cell-binding ── changed text of an existing key: the way out of a mapping with data is the conversion ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-INT-0409.bindingTargetHasLegacyMap', N'en', N'The cell "{column}" of row "{rowKey}" is already filled by a source field mapping: remove it first.', N'Column "{column}", row "{rowKey}" is already filled by a mapping of a source field, and one cell takes its number from one place. A mapping that has brought no data yet can be deleted; if it has, convert it to a binding and remove the binding. Or choose another cell.'),
    (N'err.ECR-INT-0409.bindingTargetHasLegacyMap', N'ru', N'Ячейку «{column}» строки «{rowKey}» уже заполняет сопоставление поля источника: сначала удалите его.', N'Столбец «{column}», строку «{rowKey}» уже заполняет сопоставление поля источника, а ячейка берёт число только из одного места. Сопоставление, которое ещё не принесло данных, можно удалить; если данные есть, переведите его на привязку и удалите привязку. Или выберите другую ячейку.'),
    (N'err.ECR-INT-0409.bindingTargetHasLegacyMap', N'kz', N'«{rowKey}» жолының «{column}» ұяшығын дереккөз өрісінің сәйкестендіруі толтырып тұр: алдымен оны алып тастаңыз.', N'«{column}» бағаны, «{rowKey}» жолын дереккөз өрісінің сәйкестендіруі толтырып тұр, ал ұяшық санды тек бір жерден алады. Әлі дерек әкелмеген сәйкестендіруді жоюға болады; дерек болса, оны байланысқа ауыстырып, байланысты жойыңыз. Немесе басқа ұяшықты таңдаңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding ── кінець секції ──
