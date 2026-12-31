-- COORD:b24-my-tasks: what a read says about itself, and why "Read now" is not offered (F391) --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceEntityNothingToRead', N'en', N'Nothing was started: "{code}" is not linked to a document column, a registry or events, so there is nothing to read. If a calculation takes its data, start the synchronisation of that calculation.', 1),
    (N'sources.readNow.nothing', N'en', N'Nothing reads this item yet: link it to a document column, a registry, events or a calculation.', 1),
    (N'sources.readNow.calculationRight', N'en', N'A calculation reads this item. To start it, you need the right to manage the data sources of calculations.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceEntityNothingToRead', N'ru', N'Ничего не запущено: «{code}» не связана ни с колонкой документа, ни со справочником, ни с событиями, поэтому читать нечего. Если её данные берёт расчёт, запустите синхронизацию этого расчёта.'),
    (N'err.ECR-REQ-0422.sourceEntityNothingToRead', N'kz', N'Ештеңе іске қосылмады: «{code}» құжат бағанымен де, анықтамалықпен де, оқиғалармен де байланыстырылмаған, сондықтан оқитын ештеңе жоқ. Егер оның деректерін есептеу алса, сол есептеудің синхрондауын іске қосыңыз.'),
    (N'sources.readNow.nothing', N'ru', N'Эту сущность пока ничего не читает: свяжите её с колонкой документа, справочником, событиями или расчётом.'),
    (N'sources.readNow.nothing', N'kz', N'Бұл нысанды әзірге ештеңе оқымайды: оны құжат бағанымен, анықтамалықпен, оқиғалармен немесе есептеумен байланыстырыңыз.'),
    (N'sources.readNow.calculationRight', N'ru', N'Эту сущность читает расчёт. Чтобы запустить чтение, нужно право управлять источниками данных расчётов.'),
    (N'sources.readNow.calculationRight', N'kz', N'Бұл нысанды есептеу оқиды. Оқуды бастау үшін есептеулердің дерек көздерін басқару құқығы қажет.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- Texts of keys that exist: replaced where the former text still stands.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'jobs.collectionNothingToRead', N'en', N'Nothing to read as points: an entity of kind {kind} is read by registry or event sync (or the template has no elements).',
        N'Nothing was read: this item is not linked to a document column, a registry or events, or its template has no elements.'),
    (N'jobs.collectionNothingToRead', N'ru', N'Нечего читать как точки: сущность вида {kind} читается синхронизацией справочника или событий (или у шаблона нет элементов).',
        N'Ничего не прочитано: эта сущность не связана ни с колонкой документа, ни со справочником, ни с событиями, или у её шаблона нет элементов.'),
    (N'jobs.collectionNothingToRead', N'kz', N'Нүкте ретінде оқитын ештеңе жоқ: {kind} түріндегі нысан анықтамалық немесе оқиғалар синхрондауымен оқылады (немесе үлгіде элементтер жоқ).',
        N'Ештеңе оқылмады: бұл нысан құжат бағанымен де, анықтамалықпен де, оқиғалармен де байланыстырылмаған немесе оның үлгісінде элементтер жоқ.'),
    (N'jobs.collectionRange', N'en', N'Collecting entity {sourceEntityId} for {from}…{to}',
        N'Reading the source from {from} to {to}'),
    (N'jobs.collectionRange', N'ru', N'Сбор сущности {sourceEntityId} за {from}…{to}',
        N'Чтение источника с {from} по {to}'),
    (N'jobs.collectionRange', N'kz', N'{sourceEntityId} нысанын жинау, {from}…{to}',
        N'Көзді оқу: {from} бастап {to} дейін'),
    (N'jobs.collectionEntityInactive', N'en', N'Entity {sourceEntityId}: skipped, the entity is switched off',
        N'Nothing was read: this item is switched off.'),
    (N'jobs.collectionEntityInactive', N'ru', N'Сущность {sourceEntityId}: пропуск, сущность выключена',
        N'Ничего не прочитано: эта сущность выключена.'),
    (N'jobs.collectionEntityInactive', N'kz', N'{sourceEntityId} нысаны: өткізілді, нысан өшірулі',
        N'Ештеңе оқылмады: бұл нысан өшірулі.'),
    (N'jobs.collectionDependencyWaiting', N'en', N'Entity {sourceEntityId}: skipped, waiting for a successful run of schedule {dependsOn}',
        N'Nothing was read this time: the schedule that has to run first has not succeeded yet. The next run tries again.'),
    (N'jobs.collectionDependencyWaiting', N'ru', N'Сущность {sourceEntityId}: пропуск, ожидается успешный прогон расписания {dependsOn}',
        N'На этот раз ничего не прочитано: расписание, которое должно сработать первым, ещё не выполнилось успешно. Следующий запуск попробует снова.'),
    (N'jobs.collectionDependencyWaiting', N'kz', N'{sourceEntityId} нысаны: өткізілді, {dependsOn} жоспарының сәтті іске қосылуы күтілуде',
        N'Бұл жолы ештеңе оқылмады: алдымен орындалуы тиіс жоспар әлі сәтті аяқталған жоқ. Келесі іске қосу қайта көреді.'),
    (N'jobs.partitionShortage', N'en', N'PARTITION SHORTAGE: {ahead}',
        N'The database is not prepared for enough months ahead (ready: {ahead}). Tell the database administrator.'),
    (N'jobs.partitionShortage', N'ru', N'НЕХВАТКА ПАРТИЦИЙ: {ahead}',
        N'База данных подготовлена на слишком мало месяцев вперёд (готово: {ahead}). Сообщите администратору базы.'),
    (N'jobs.partitionShortage', N'kz', N'ПАРТИЦИЯЛАР ЖЕТІСПЕЙДІ: {ahead}',
        N'Дерекқор алдағы айларға жеткілікті дайындалмаған (дайыны: {ahead}). Дерекқор әкімшісіне хабарлаңыз.'),
    (N'jobs.consistencyRecalcOrphaned', N'en', N'Recalculating IsOrphaned',
        N'Checking rows whose registry entry is gone'),
    (N'jobs.consistencyRecalcOrphaned', N'ru', N'Пересчёт IsOrphaned',
        N'Проверка строк, запись справочника которых исчезла'),
    (N'jobs.consistencyRecalcOrphaned', N'kz', N'IsOrphaned қайта есептеу',
        N'Анықтамалықтағы жазбасы жоғалған жолдарды тексеру'),
    (N'jobs.materializeNoMappings', N'en', N'No materialized mappings',
        N'No document column takes its data from this source item.'),
    (N'jobs.materializeNoMappings', N'ru', N'Нет материализуемых сопоставлений',
        N'Ни одна колонка документа не берёт данные из этой сущности источника.'),
    (N'jobs.materializeNoMappings', N'kz', N'Материалдандырылатын сәйкестендірулер жоқ',
        N'Бірде-бір құжат бағаны деректі осы көз нысанынан алмайды.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
