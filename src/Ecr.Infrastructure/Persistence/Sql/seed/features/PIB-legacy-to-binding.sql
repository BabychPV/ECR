-- PIB:legacy-to-binding ── ru/kz: D-603 крок 10 — «Перевести на прив'язку» (мапінги поля на одну комірку → прив'язки комірок до PI) ──
-- ⚠ Окремий файл: паралельні кроки D-603 дописують інші файли PIB-*.sql — без конфлікту злиття.
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.legacyConversionScope', N'ru', N'Перевод требует ровно одних границ (сущность источника, таблица или версия шаблона) и разных сопоставлений (не больше {max}).'),
    (N'err.ECR-REQ-0422.legacyConversionScope', N'kz', N'Ауыстыру үшін дәл бір шек (дереккөз нысаны, кесте немесе үлгі нұсқасы) және әртүрлі сәйкестендірулер ({max}-ден аспайтын) қажет.'),
    (N'err.ECR-REQ-0422.legacyConversionTooMany', N'ru', N'В границах больше {max} сопоставлений: переводите частями (по таблице или по сущности).'),
    (N'err.ECR-REQ-0422.legacyConversionTooMany', N'kz', N'Шекте {max}-ден көп сәйкестендіру бар: бөліктерге бөліп ауыстырыңыз (кесте немесе нысан бойынша).'),
    (N'err.ECR-INT-0405.templateVersion', N'ru', N'Версия шаблона не найдена.'),
    (N'err.ECR-INT-0405.templateVersion', N'kz', N'Үлгі нұсқасы табылмады.'),
    (N'err.ECR-INT-0409.legacyMapChanged', N'ru', N'Сопоставление изменили после пробного запуска. Повторите проверку.'),
    (N'err.ECR-INT-0409.legacyMapChanged', N'kz', N'Сәйкестендіру сынақ іске қосудан кейін өзгертілді. Тексеруді қайталаңыз.'),
    (N'err.ECR-INT-0409.legacyMapTargetDeleted', N'ru', N'Столбец «{column}» удалён из шаблона: переводить сопоставление некуда.'),
    (N'err.ECR-INT-0409.legacyMapTargetDeleted', N'kz', N'«{column}» бағаны үлгіден жойылған: сәйкестендіруді ауыстыратын орын жоқ.'),
    (N'err.ECR-INT-0422.legacyAggregationUnsupported', N'ru', N'Преобразование «{transform}» сопоставления не является свёрткой привязки: соответствия нет.'),
    (N'err.ECR-INT-0422.legacyAggregationUnsupported', N'kz', N'Сәйкестендірудің «{transform}» түрлендіруі байланыс жинақтауы емес: сәйкесі жоқ.'),
    (N'err.ECR-INT-0409.legacyMapCellShared', N'ru', N'На ячейку «{column}» строки «{rowKey}» направлено сопоставлений: {maps}. Приостановленные тоже считаются: их можно запустить снова. Оставьте одно, остальные удалите в списке сопоставлений и повторите проверку.'),
    (N'err.ECR-INT-0409.legacyMapCellShared', N'kz', N'«{rowKey}» жолының «{column}» ұяшығына бағытталған сәйкестендірулер: {maps}. Кідіртілгендері де саналады: оларды қайта іске қосуға болады. Біреуін қалдырып, қалғандарын сәйкестендірулер тізімінен жойыңыз да, тексеруді қайталаңыз.'),
    (N'err.ECR-INT-0409.legacyMapVersionSplit', N'ru', N'Часть периодов таблицы «{table}» живёт на другой версии шаблона (перенос «с месяца»): привязка туда не писала бы.'),
    (N'err.ECR-INT-0409.legacyMapVersionSplit', N'kz', N'«{table}» кестесі кезеңдерінің бір бөлігі үлгінің басқа нұсқасында («айдан бастап» көшіру): байланыс оларға жазбас еді.'),
    (N'integrationAudit.fieldMapConvertedToBinding', N'ru', N'Сопоставление поля «{field}» переведено на привязку ячейки «{column}» строки «{row}».'),
    (N'integrationAudit.fieldMapConvertedToBinding', N'kz', N'«{field}» өрісінің сәйкестендіруі «{row}» жолының «{column}» ұяшығының байланысына ауыстырылды.'),
    (N'integrationAudit.cellBindingConverted', N'ru', N'Ячейка «{column}» строки «{row}» привязана к полю PI «{field}» при переводе сопоставления.'),
    (N'integrationAudit.cellBindingConverted', N'kz', N'Сәйкестендіруді ауыстыру кезінде «{row}» жолының «{column}» ұяшығы «{field}» PI өрісіне байланыстырылды.'),
    (N'piBinding.legacy.open', N'ru', N'Перевести на привязку…'),
    (N'piBinding.legacy.open', N'kz', N'Байланысқа ауыстыру…'),
    (N'piBinding.legacy.title', N'ru', N'Перевести сопоставления поля на привязки ячеек'),
    (N'piBinding.legacy.title', N'kz', N'Өріс сәйкестендірулерін ұяшық байланыстарына ауыстыру'),
    (N'piBinding.legacy.hint', N'ru', N'Каждое сопоставление поля на одну ячейку станет привязкой этой ячейки к PI: тот же тег, та же свёртка, окно — календарный месяц, то есть те же числа, что и раньше. Значения ячеек не меняются; значения, введённые людьми, остаются ручными вместо PI. Сопоставление остаётся источником сбора.'),
    (N'piBinding.legacy.hint', N'kz', N'Бір ұяшыққа арналған әр өріс сәйкестендіруі осы ұяшықтың PI-ге байланысына айналады: сол тег, сол жинақтау, терезе — күнтізбелік ай, яғни бұрынғы сандар. Ұяшық мәндері өзгермейді; адамдар енгізген мәндер PI орнына қолмен енгізілген болып қалады. Сәйкестендіру жинау көзі болып қалады.'),
    (N'piBinding.legacy.scopeTable', N'ru', N'Эта таблица'),
    (N'piBinding.legacy.scopeTable', N'kz', N'Осы кесте'),
    (N'piBinding.legacy.scopeVersion', N'ru', N'Вся версия шаблона'),
    (N'piBinding.legacy.scopeVersion', N'kz', N'Үлгінің бүкіл нұсқасы'),
    (N'piBinding.legacy.summary', N'ru', N'Можно перевести: {convertible} из {total}; ручными останутся ячеек: {manual}.'),
    (N'piBinding.legacy.summary', N'kz', N'Ауыстыруға болады: {total} ішінен {convertible}; қолмен енгізілген болып қалатын ұяшықтар: {manual}.'),
    (N'piBinding.legacy.empty', N'ru', N'Сопоставлений поля на одну ячейку нет — переводить нечего.'),
    (N'piBinding.legacy.empty', N'kz', N'Бір ұяшыққа арналған өріс сәйкестендірулері жоқ — ауыстыратын ештеңе жоқ.'),
    (N'piBinding.legacy.col.table', N'ru', N'Таблица'),
    (N'piBinding.legacy.col.table', N'kz', N'Кесте'),
    (N'piBinding.legacy.col.manual', N'ru', N'Ручные значения'),
    (N'piBinding.legacy.col.manual', N'kz', N'Қолмен енгізілген мәндер'),
    (N'piBinding.legacy.ok', N'ru', N'Будет переведено'),
    (N'piBinding.legacy.ok', N'kz', N'Ауыстырылады'),
    (N'piBinding.legacy.paused', N'ru', N'Сопоставление на паузе'),
    (N'piBinding.legacy.paused', N'kz', N'Сәйкестендіру кідіртілген'),
    (N'piBinding.legacy.pick', N'ru', N'Переводить это сопоставление'),
    (N'piBinding.legacy.pick', N'kz', N'Осы сәйкестендіруді ауыстыру'),
    (N'piBinding.legacy.apply', N'ru', N'Перевести ({count})'),
    (N'piBinding.legacy.apply', N'kz', N'Ауыстыру ({count})'),
    (N'piBinding.legacy.done', N'ru', N'Переведено: {converted}; ручных значений сохранено: {kept}.'),
    (N'piBinding.legacy.done', N'kz', N'Ауыстырылды: {converted}; сақталған қолмен енгізілген мәндер: {kept}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:legacy-to-binding ── кінець секції ──
-- PIB:legacy-to-binding ── en: D-603 крок 10; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.legacyConversionScope', N'en', N'Conversion needs exactly one scope (source entity, table or template version) and distinct mappings (at most {max}).', 1),
    (N'err.ECR-REQ-0422.legacyConversionTooMany', N'en', N'The scope has more than {max} mappings: convert in parts (per table or per entity).', 1),
    (N'err.ECR-INT-0405.templateVersion', N'en', N'Template version not found.', 1),
    (N'err.ECR-INT-0409.legacyMapChanged', N'en', N'The mapping was changed after the trial run. Check again.', 1),
    (N'err.ECR-INT-0409.legacyMapTargetDeleted', N'en', N'Column "{column}" was deleted from the template: there is nowhere to convert the mapping to.', 1),
    (N'err.ECR-INT-0422.legacyAggregationUnsupported', N'en', N'The mapping transform "{transform}" is not a binding aggregation: there is no equivalent.', 1),
    (N'err.ECR-INT-0409.legacyMapCellShared', N'en', N'Mappings that point at cell "{column}" of row "{rowKey}": {maps}. Paused ones count too, for they can be started again. Keep one, delete the others in the list of mappings and check again.', 1),
    (N'err.ECR-INT-0409.legacyMapVersionSplit', N'en', N'Some periods of table "{table}" live on another template version (transfer "from month"): a binding would not write there.', 1),
    (N'integrationAudit.fieldMapConvertedToBinding', N'en', N'Mapping of field "{field}" converted to a binding of cell "{column}" in row "{row}".', 1),
    (N'integrationAudit.cellBindingConverted', N'en', N'Cell "{column}" in row "{row}" bound to PI field "{field}" by mapping conversion.', 1),
    (N'piBinding.legacy.open', N'en', N'Convert to bindings…', 1),
    (N'piBinding.legacy.title', N'en', N'Convert field mappings to cell bindings', 1),
    (N'piBinding.legacy.hint', N'en', N'Each field mapping that fills one cell becomes a PI binding of that cell: the same tag, the same aggregation, a calendar-month window, so the same numbers as before. Cell values do not change; values entered by people stay as manual values instead of PI. The mapping stays as the collection source.', 1),
    (N'piBinding.legacy.scopeTable', N'en', N'This table', 1),
    (N'piBinding.legacy.scopeVersion', N'en', N'Whole template version', 1),
    (N'piBinding.legacy.summary', N'en', N'Can be converted: {convertible} of {total}; cells keeping a manual value: {manual}.', 1),
    (N'piBinding.legacy.empty', N'en', N'No field mappings that fill a single cell — nothing to convert.', 1),
    (N'piBinding.legacy.col.table', N'en', N'Table', 1),
    (N'piBinding.legacy.col.manual', N'en', N'Manual values', 1),
    (N'piBinding.legacy.ok', N'en', N'Will be converted', 1),
    (N'piBinding.legacy.paused', N'en', N'Mapping paused', 1),
    (N'piBinding.legacy.pick', N'en', N'Convert this mapping', 1),
    (N'piBinding.legacy.apply', N'en', N'Convert ({count})', 1),
    (N'piBinding.legacy.done', N'en', N'Converted: {converted}; manual values kept: {kept}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- The refusal says that paused mappings count as well; existing databases get the new text here.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-INT-0409.legacyMapCellShared', N'en', N'Cell "{column}" of row "{rowKey}" is filled by {maps} mappings: keep one.', N'Mappings that point at cell "{column}" of row "{rowKey}": {maps}. Paused ones count too, for they can be started again. Keep one, delete the others in the list of mappings and check again.'),
    (N'err.ECR-INT-0409.legacyMapCellShared', N'ru', N'Ячейку «{column}» строки «{rowKey}» заполняют {maps} сопоставления: оставьте одно.', N'На ячейку «{column}» строки «{rowKey}» направлено сопоставлений: {maps}. Приостановленные тоже считаются: их можно запустить снова. Оставьте одно, остальные удалите в списке сопоставлений и повторите проверку.'),
    (N'err.ECR-INT-0409.legacyMapCellShared', N'kz', N'«{rowKey}» жолының «{column}» ұяшығын {maps} сәйкестендіру толтырады: біреуін қалдырыңыз.', N'«{rowKey}» жолының «{column}» ұяшығына бағытталған сәйкестендірулер: {maps}. Кідіртілгендері де саналады: оларды қайта іске қосуға болады. Біреуін қалдырып, қалғандарын сәйкестендірулер тізімінен жойыңыз да, тексеруді қайталаңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PIB:legacy-to-binding ── кінець секції ──
