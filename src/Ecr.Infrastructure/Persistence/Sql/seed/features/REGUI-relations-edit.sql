-- REGUI:relations-edit -- ru/kz: add a relation on the Relations tab, where it comes from, why a published one stays; search in the bindings list (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'registries.addRelation', N'ru', N'Добавить связь'),
    (N'registries.addRelation', N'kz', N'Байланыс қосу'),
    (N'registries.newRelation', N'ru', N'Новая связь'),
    (N'registries.newRelation', N'kz', N'Жаңа байланыс'),
    (N'registries.newRelationHint', N'ru', N'Новая связь — это поле типа Lookup, оно видно и на вкладке «Поля». Она начнёт действовать после публикации черновика, до публикации её можно убрать.'),
    (N'registries.newRelationHint', N'kz', N'Жаңа байланыс — Lookup түріндегі өріс, ол «Өрістер» қойындысында да көрінеді. Ол жоба жарияланғаннан кейін күшіне енеді, жарияланғанға дейін оны алып тастауға болады.'),
    (N'registries.relationsEmptyAdd', N'ru', N'Связь указывает из записи этого справочника на запись другого. Нажмите «Добавить связь» и выберите справочник.'),
    (N'registries.relationsEmptyAdd', N'kz', N'Байланыс осы анықтамалықтың жазбасынан басқа анықтамалықтың жазбасына сілтейді. «Байланыс қосу» түймесін басып, анықтамалықты таңдаңыз.'),
    (N'registries.relationsRemoveHint', N'ru', N'Опубликованную связь удалить нельзя: записи хранят значения её поля.'),
    (N'registries.relationsLeaveEmptyHint', N'ru', N'Если связь больше не нужна, оставьте поле пустым в записях: {fields}.'),
    (N'registries.relationsRequiredHint', N'ru', N'Обязательное поле пустым не сохранить, выберите в записях другое значение: {fields}. Пока значений нет ни в одной записи, здесь можно выбрать другой справочник.'),
    (N'registries.relationsRemoveHint', N'kz', N'Жарияланған байланысты жоюға болмайды: жазбалар оның өрісінің мәндерін сақтайды.'),
    (N'registries.relationsLeaveEmptyHint', N'kz', N'Байланыс енді қажет болмаса, жазбаларда өрісті бос қалдырыңыз: {fields}.'),
    (N'registries.relationsRequiredHint', N'kz', N'Міндетті өрісті бос күйінде сақтау мүмкін емес, жазбаларда басқа мәнді таңдаңыз: {fields}. Ешбір жазбада мән болмаса, осында басқа анықтамалықты таңдауға болады.'),
    (N'registries.relationsOpenRecords', N'ru', N'Открыть записи'),
    (N'registries.relationsOpenRecords', N'kz', N'Жазбаларды ашу'),
    (N'registries.relationSource', N'ru', N'Откуда'),
    (N'registries.relationSource', N'kz', N'Қайдан'),
    (N'registries.relationSource.field', N'ru', N'Поле этого справочника'),
    (N'registries.relationSource.field', N'kz', N'Осы анықтамалықтың өрісі'),
    (N'registries.relationSource.data', N'ru', N'Связи между записями'),
    (N'registries.relationSource.data', N'kz', N'Жазбалар арасындағы байланыстар'),
    (N'methodologies.bindingSearch', N'ru', N'Найти по таблице, столбцу, выходу или условию'),
    (N'methodologies.bindingSearch', N'kz', N'Кесте, баған, шығыс немесе шарт бойынша іздеу'),
    (N'methodologies.bindingSearchFound', N'ru', N'Подходит {found} из {count}'),
    (N'methodologies.bindingSearchFound', N'kz', N'{count} ішінен {found} сәйкес келеді'),
    (N'methodologies.bindingSearchClear', N'ru', N'Очистить поиск'),
    (N'methodologies.bindingSearchClear', N'kz', N'Іздеуді тазалау'),
    (N'methodologies.bindingSearchNone', N'ru', N'Ни одна из {count} привязок не содержит «{text}». Измените или очистите поиск.'),
    (N'methodologies.bindingSearchNone', N'kz', N'{count} байланыстырудың ешқайсысында «{text}» жоқ. Іздеуді өзгертіңіз немесе тазалаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- REGUI:relations-edit -- end --

-- REGUI:relations-edit -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'registries.addRelation', N'en', N'Add relation', 1),
    (N'registries.newRelation', N'en', N'New relation', 1),
    (N'registries.newRelationHint', N'en', N'A new relation is a field of type Lookup, shown on the Fields tab too. It takes effect when the draft is published; until then you can remove it.', 1),
    (N'registries.relationsEmptyAdd', N'en', N'A relation points from a record of this registry to a record of another one. Press “Add relation” and choose the registry.', 1),
    (N'registries.relationsRemoveHint', N'en', N'A published relation can’t be removed: records keep the values of its field.', 1),
    (N'registries.relationsLeaveEmptyHint', N'en', N'If a relation is no longer needed, leave its field empty in the records: {fields}.', 1),
    (N'registries.relationsRequiredHint', N'en', N'A required field can’t be saved empty, so choose another value in the records: {fields}. While no record holds a value, you can choose another registry here.', 1),
    (N'registries.relationsOpenRecords', N'en', N'Open the records', 1),
    (N'registries.relationSource', N'en', N'Comes from', 1),
    (N'registries.relationSource.field', N'en', N'Field of this registry', 1),
    (N'registries.relationSource.data', N'en', N'Links between records', 1),
    (N'methodologies.bindingSearch', N'en', N'Find by table, column, output or condition', 1),
    (N'methodologies.bindingSearchFound', N'en', N'{found} of {count} match', 1),
    (N'methodologies.bindingSearchClear', N'en', N'Clear the search', 1),
    (N'methodologies.bindingSearchNone', N'en', N'None of the {count} bindings contains “{text}”. Change or clear the search.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- REGUI:relations-edit -- end --
