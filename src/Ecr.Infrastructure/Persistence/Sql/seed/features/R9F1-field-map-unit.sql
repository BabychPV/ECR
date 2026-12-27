-- R9F1:fieldMapUnit ── ru/kz: ціль мапінгу у колонку з одиницею — одиниця колонки (F1-02); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.fieldMapTargetNotColumnUnit', N'ru', N'Целевая единица сопоставления должна быть единицей колонки: ячейка хранит значение именно в ней.'),
    (N'err.ECR-REQ-0422.fieldMapTargetNotColumnUnit', N'kz', N'Сәйкестендірудің мақсатты бірлігі бағанның бірлігі болуы керек: ұяшық мәнді дәл сол бірлікте сақтайды.'),
    (N'err.ECR-REQ-0422.fieldMapTargetNotRowUnit', N'ru', N'Сопоставление не сохранено: в строке «{rowKey}» числа хранятся в единице {unit}, а целевая единица выбрана другая. Выберите {unit} или оставьте поле пустым: система возьмёт единицу строки сама.'),
    (N'err.ECR-REQ-0422.fieldMapTargetNotRowUnit', N'kz', N'Сәйкестендіру сақталмады: «{rowKey}» жолындағы сандар {unit} бірлігінде сақталады, ал мақсатты бірлік басқа таңдалған. {unit} бірлігін таңдаңыз немесе өрісті бос қалдырыңыз: жүйе жолдың бірлігін өзі алады.'),
    (N'consistency.rule.SOURCE_UNIT_NOT_OF_CELL', N'ru', N'Источник пишет в ячейку без её единицы'),
    (N'consistency.rule.SOURCE_UNIT_NOT_OF_CELL', N'kz', N'Дереккөз ұяшыққа оның бірлігінсіз жазады'),
    (N'consistency.finding.SOURCE_UNIT_NOT_OF_CELL', N'ru', N'Поле «{field}» источника {source} заполняет ячейку {table}.{column}, строка {row}, с единицей {unit}, а в сопоставлении целевая единица: {mapUnit}. Если источник отдаёт число в другой единице, в ячейке стоит неверное число. Сравните единицу в источнике с {unit}. Если они разные, преобразуйте сопоставление в привязку ячейки, снимите все привязки этого поля и привяжите ячейку заново: новая привязка возьмёт её единицу, а первый сбор сверит её с источником. Для ячеек с разными единицами заведите отдельные сущности источника. Утверждённые месяцы сами не изменятся.'),
    (N'consistency.finding.SOURCE_UNIT_NOT_OF_CELL', N'kz', N'{source} дереккөзінің «{field}» өрісі {table}.{column} ұяшығын ({row} жолы) толтырады, оның бірлігі {unit}, ал сәйкестендірудегі мақсатты бірлік: {mapUnit}. Дереккөз санды басқа бірлікте берсе, ұяшықтағы сан қате. Дереккөздегі бірлікті {unit} бірлігімен салыстырыңыз. Олар әртүрлі болса, сәйкестендіруді ұяшық байланысына түрлендіріп, осы өрістің барлық байланыстарын алып тастаңыз да, ұяшықты қайта байланыстырыңыз: жаңа байланыс оның бірлігін алады, ал алғашқы жинау оны дереккөзбен салыстырады. Бірліктері әртүрлі ұяшықтар үшін дереккөздің бөлек нысандарын жасаңыз. Бекітілген айлар өздігінен өзгермейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- R9F1:fieldMapUnit ── кінець секції ──

-- R9F1:fieldMapUnit ── F1-02: ціль мапінгу у колонку з одиницею — одиниця колонки (`CreateEntityFieldMapHandler.ApplyUnitsAsync`) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.fieldMapTargetNotColumnUnit', N'en', N'The target unit of the mapping must be the unit of the column: the cell stores its value in that unit.', 1),
    (N'err.ECR-REQ-0422.fieldMapTargetNotRowUnit', N'en', N'The mapping was not saved: the numbers in row "{rowKey}" are kept in {unit}, but another target unit was chosen. Choose {unit} or leave the field empty: the system takes the unit of the row itself.', 1),
    (N'consistency.rule.SOURCE_UNIT_NOT_OF_CELL', N'en', N'A source writes into a cell without its unit', 1),
    (N'consistency.finding.SOURCE_UNIT_NOT_OF_CELL', N'en', N'Field "{field}" of source {source} fills the cell {table}.{column}, row {row}, whose unit is {unit}, but the target unit of the mapping is: {mapUnit}. If the source gives the number in another unit, the cell holds a wrong number. Compare the unit in the source with {unit}. If they differ, convert the mapping to a cell binding, remove all bindings of this field and bind the cell again: the new binding takes its unit, and the first collection checks it against the source. For cells with different units, set up separate source entities. Approved months do not change by themselves.', 1)
    -- ru/kz — окремою порцією `R9F1:fieldMapUnit` у блоці I18N нижче.
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- R9F1:fieldMapUnit ── кінець секції ──
