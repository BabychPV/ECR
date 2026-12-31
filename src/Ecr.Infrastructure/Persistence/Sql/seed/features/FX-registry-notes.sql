-- FX-registry-notes ── ru/kz: how numbers of a calculation came about when a registry entry is not in force or not chosen (F400)
-- ⚠ kz: working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'calculation.registryNote.draft', N'ru', N'Посчитано без строк записи справочника, которая является черновиком или выключена'),
    (N'calculation.registryNote.draft', N'kz', N'Анықтамалықтың жоба күйіндегі немесе өшірілген жазбасының жолдарынсыз есептелді'),
    (N'calculation.registryNote.ended', N'ru', N'Посчитано без строк записи справочника, срок которой закончился до периода'),
    (N'calculation.registryNote.ended', N'kz', N'Мерзімі кезеңге дейін аяқталған анықтамалық жазбасының жолдарынсыз есептелді'),
    (N'calculation.registryNote.notYet', N'ru', N'Посчитано без строк записи справочника, которая начинает действовать после периода'),
    (N'calculation.registryNote.notYet', N'kz', N'Кезеңнен кейін күшіне енетін анықтамалық жазбасының жолдарынсыз есептелді'),
    (N'calculation.registryNote.partOfMonth', N'ru', N'Посчитано без строк записи справочника, которая действовала только часть периода'),
    (N'calculation.registryNote.partOfMonth', N'kz', N'Кезеңнің кейбір күндерінде ғана күшінде болған анықтамалық жазбасының жолдарынсыз есептелді'),
    (N'calculation.registryNote.notChosen', N'ru', N'Посчитано как «ничего не найдено»: запись справочника не выбрана'),
    (N'calculation.registryNote.notChosen', N'kz', N'«Ештеңе табылмады» деп есептелді: анықтамалық жазбасы таңдалмаған'),
    (N'calculation.registryNote.noRow', N'ru', N'Посчитано как «ничего не найдено»: у выбранной записи справочника нет такой строки'),
    (N'calculation.registryNote.noRow', N'kz', N'«Ештеңе табылмады» деп есептелді: таңдалған анықтамалық жазбасында мұндай жол жоқ'),
    (N'calculation.registryNote.unclear', N'ru', N'Ничего не найдено, но в справочнике есть недействующие строки: возможно, нужны именно они'),
    (N'calculation.registryNote.unclear', N'kz', N'Ештеңе табылмады, бірақ анықтамалықта күшінде жоқ жолдар бар: олар осында керек болуы мүмкін'),
    (N'calculation.registryNote.historyNotRead', N'ru', N'К этому периоду разрешение изменилось, а расчёт читает только то, что указано в ячейке'),
    (N'calculation.registryNote.historyNotRead', N'kz', N'Осы кезеңге дейін рұқсат өзгерген, ал есептеу тек ұяшықта көрсетілгенін оқиды'),
    (N'calculation.registryNote.noTable', N'ru', N'В документе за этот период нет таблицы, по которой расчёт складывает или считает строки'),
    (N'calculation.registryNote.noTable', N'kz', N'Құжатта осы кезеңде есептеу жолдарын қосатын немесе санайтын кесте жоқ'),
    (N'inspector.issues.registryNote.noTableWhy', N'ru', N'Так было при последнем расчёте. Сумма по такой таблице не имеет значения, а число строк равно 0. Проверьте, должна ли таблица быть в документе. Если нет, в методологии нужно учесть её отсутствие. Числа утверждённого периода не меняются.'),
    (N'inspector.issues.registryNote.noTableWhy', N'kz', N'Соңғы есептеуде солай болған. Мұндай кесте бойынша қосындының мәні жоқ, ал жолдар саны 0-ге тең. Кесте құжатта болуы керек пе, тексеріңіз. Керек болмаса, әдістемеде оның жоқтығын ескеру қажет. Бекітілген кезеңнің сандары өзгермейді.'),
    (N'calculation.registryNote.rowsOff', N'ru', N'У выбранной записи справочника есть выключенные строки: число посчитано без них'),
    (N'calculation.registryNote.rowsOff', N'kz', N'Таңдалған анықтамалық жазбасында өшірілген жолдар бар: сан оларсыз есептелді'),
    (N'inspector.issues.registryNote.why', N'ru', N'Так было при последнем расчёте: числа всё равно выданы, и они могут быть занижены. Проверьте запись справочника и строки таблицы. Если что-то исправите, пересчитайте документ. Числа утверждённого периода не меняются.'),
    (N'inspector.issues.registryNote.why', N'kz', N'Соңғы есептеуде солай болған: сандар бәрібір берілді, және олар төмен болуы мүмкін. Анықтамалық жазбасын және кесте жолдарын тексеріңіз. Бірдеңені түзетсеңіз, құжатты қайта есептеңіз. Бекітілген кезеңнің сандары өзгермейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FX-registry-notes ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'calculation.registryNote.draft', N'en', N'Counted without the rows of a registry entry that is a draft or is switched off', 1),
    (N'calculation.registryNote.ended', N'en', N'Counted without the rows of a registry entry that ended before the period', 1),
    (N'calculation.registryNote.notYet', N'en', N'Counted without the rows of a registry entry that starts after the period', 1),
    (N'calculation.registryNote.partOfMonth', N'en', N'Counted without the rows of a registry entry that was in force on some days of the period only', 1),
    (N'calculation.registryNote.notChosen', N'en', N'Counted as nothing found: no registry entry is chosen', 1),
    (N'calculation.registryNote.noRow', N'en', N'Counted as nothing found: the chosen registry entry has no such row', 1),
    (N'calculation.registryNote.unclear', N'en', N'Nothing was found, but the registry has rows that are not in force: they may belong here', 1),
    (N'calculation.registryNote.historyNotRead', N'en', N'The permit has changed by this period, and the calculation reads only the one in the cell', 1),
    (N'calculation.registryNote.noTable', N'en', N'In this period the document does not have a table whose rows the calculation adds up or counts', 1),
    (N'inspector.issues.registryNote.noTableWhy', N'en', N'So it was at the last calculation. A sum over such a table has no value, and a count of its rows is 0. Check whether the document should have the table. If not, the methodology has to allow for its absence. The numbers of an approved period do not change.', 1),
    (N'calculation.registryNote.rowsOff', N'en', N'The chosen registry entry has rows that are switched off: the number was counted without them', 1),
    (N'inspector.issues.registryNote.why', N'en', N'So it was at the last calculation: the numbers were given all the same, and they may be too low. Check the registry entry and the rows of the table. If you correct something, recalculate the document. The numbers of an approved period do not change.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FX-registry-notes ── end of section ──
