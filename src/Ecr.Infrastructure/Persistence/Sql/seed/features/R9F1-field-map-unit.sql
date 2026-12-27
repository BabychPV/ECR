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
    (N'consistency.finding.SOURCE_UNIT_NOT_OF_CELL', N'ru', N'Поле «{field}» источника {source} заполняет ячейку {table}.{column}, строка {row}, с единицей {unit}, а в сопоставлении целевая единица: {mapUnit}. Если источник отдаёт другую единицу, в ячейке неверное число: сравните их. Чтобы исправить, нажмите «Перевести на привязку…», если привязки ещё нет, затем «Снять привязку» у всех ячеек поля и привяжите ячейку заново: сопоставление без единицы возьмёт единицу ячейки. Если в нём другая единица или оно заполняет справочник, сначала удалите его; если удалить нельзя, приостановите его и привяжите ячейку через отдельную сущность источника. Ячейкам с разными единицами тоже нужны отдельные сущности. Что будет с числами: после снятия они остаются в ячейках, после новой привязки открытые периоды пересчитаются по собранным значениям. Если источник назовёт другую единицу, сбор подождёт, пока вы её примете, и переведёт числа. Введённые вручную числа, закрытые и утверждённые периоды сами не изменятся.'),
    (N'consistency.finding.SOURCE_UNIT_NOT_OF_CELL', N'kz', N'{source} дереккөзінің «{field}» өрісі {table}.{column} ұяшығын ({row} жолы) толтырады, оның бірлігі {unit}, ал сәйкестендірудегі мақсатты бірлік: {mapUnit}. Дереккөз басқа бірлік берсе, ұяшықтағы сан қате: оларды салыстырыңыз. Түзету үшін байланыс әлі болмаса, «Байланысқа ауыстыру…» түймесін, содан кейін өрістің барлық ұяшығында «Байланысты алып тастау» түймесін басып, ұяшықты қайта байланыстырыңыз: бірліксіз сәйкестендіру ұяшықтың бірлігін алады. Онда басқа бірлік болса немесе ол анықтамалықты толтырса, алдымен оны жойыңыз; жойылмаса, кідіртіп, ұяшықты дереккөздің бөлек нысаны арқылы байланыстырыңыз. Бірліктері әртүрлі ұяшықтарға да бөлек нысандар керек. Сандар: алып тастағанда ұяшықта қалады, қайта байланыстырғанда ашық кезеңдер жиналған мәндерден қайта есептеледі. Дереккөз басқа бірлікті атаса, жинау сіз оны қабылдағанша күтеді, сосын сандарды түрлендіреді. Қолмен енгізілген сандар, жабық және бекітілген кезеңдер өздігінен өзгермейді.')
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
    (N'consistency.finding.SOURCE_UNIT_NOT_OF_CELL', N'en', N'Field "{field}" of source {source} fills the cell {table}.{column}, row {row}, whose unit is {unit}, but the target unit of the mapping is: {mapUnit}. If the source gives another unit, the cell holds a wrong number: compare them. To correct it, click "Convert to bindings…" if the field has no cell binding yet, then "Remove binding" for every cell of the field, and bind the cell again: a mapping without a unit takes the unit of the cell. If it has another unit or fills a registry, delete it before binding again; if it cannot be deleted, pause it and bind the cell through a separate source entity. Cells with different units need separate entities too. What happens to the numbers: removing leaves them in the cells; after binding again the open periods are worked out from the collected values. If the source names another unit, collection waits until you accept it, and then converts them. Typed numbers and closed or approved periods do not change by themselves.', 1)
    -- ru/kz — окремою порцією `R9F1:fieldMapUnit` у блоці I18N нижче.
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- R9F1:fieldMapUnit ── кінець секції ──
