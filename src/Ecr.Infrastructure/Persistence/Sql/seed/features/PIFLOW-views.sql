-- PIFLOW:views ── PI-FLOW-C2 (D-597, AC-7/8/9): дані з вʼюх і запит за шаблоном, атрибут ключа, вʼюхи немає ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.keyAttributeInvalid', N'en', N'The key attribute must be 1 to {max} characters long.', 1),
    (N'err.ECR-REQ-0422.keyAttributeLocked', N'en', N'The key attribute of {entity} cannot be changed: records have already been synchronised by it. Create a new entity for a different key.', 1),
    (N'err.ECR-INT-0422.sourceViewMissing', N'en', N'View {view} does not exist in source {dataSource} (its template may have been removed from PI AF after the migration). Nothing was read and nothing was deleted; choose another view or the template itself.', 1),
    (N'err.ECR-INT-0422.templateAttributesRequired', N'en', N'The template query for {template} in source {dataSource} names no attributes: map at least one field of this entity first.', 1),
    (N'err.ECR-INT-0422.sourceRowKeyMissing', N'en', N'A row of the view or template has no value of the key attribute: the row is skipped, and missing records are not judged in this run.', 1),
    (N'jobs.sourceRowsKeyMissing', N'en', N'{count} events have no value of the key attribute {attribute}: they are skipped, and missing events are not judged in this run.', 1),
    (N'coverageEvents.sourceViewMissing', N'en', N'View {view} does not exist in PI (its template may have been removed after the migration): nothing was read, nothing was deleted. Choose another view or the template itself.', 1),
    (N'err.ECR-INT-0422.sourceRowKeyDuplicate', N'en', N'Several rows of the view or template have the same value of the key attribute: they are skipped, and missing records are not judged in this run. Make the key values unique in PI AF.', 1),
    (N'coverageEvents.sourceRowKeyDuplicate', N'en', N'Events {ids} have the same value {key} of the key attribute {attribute}: none of them was written, and missing events are not judged in this run. Make the key values unique in PI AF.', 1),
    (N'piflow.keyAttribute', N'en', N'Key attribute', 1),
    (N'piflow.keyAttributePlaceholder', N'en', N'for example IssueId', 1),
    (N'piflow.keyAttributeHint', N'en', N'An attribute whose value identifies the same element or event between runs. Leave it empty to match by the PI ID; set it when PI IDs change (for example after a server move).', 1),
    (N'piflow.keyAttributeEdit', N'en', N'Key', 1),
    (N'piflow.keyAttributeByPiId', N'en', N'by PI ID', 1),
    (N'piflow.keyAttributeTitle', N'en', N'Key attribute — {entity}', 1),
    (N'piflow.keyAttributeSaved', N'en', N'Key attribute saved.', 1),
    (N'integrationAudit.keyAttributeChanged', N'en', N'Key attribute of collection entity "{entity}" set to {attribute}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.keyAttributeInvalid', N'ru', N'Атрибут ключа — от 1 до {max} символов.'),
    (N'err.ECR-REQ-0422.keyAttributeInvalid', N'kz', N'Кілт атрибуты 1-ден {max} таңбаға дейін болуы керек.'),
    (N'err.ECR-REQ-0422.keyAttributeLocked', N'ru', N'Атрибут ключа сущности {entity} нельзя изменить: по нему уже синхронизированы записи. Для другого ключа создайте новую сущность.'),
    (N'err.ECR-REQ-0422.keyAttributeLocked', N'kz', N'{entity} нысанының кілт атрибутын өзгерту мүмкін емес: ол бойынша жазбалар синхрондалған. Басқа кілт үшін жаңа нысан жасаңыз.'),
    (N'err.ECR-INT-0422.sourceViewMissing', N'ru', N'Вью {view} нет в источнике {dataSource} (её шаблон мог быть удалён из PI AF после перехода). Ничего не прочитано и ничего не удалено; выберите другую вью или сам шаблон.'),
    (N'err.ECR-INT-0422.sourceViewMissing', N'kz', N'{dataSource} көзінде {view} вьюі жоқ (оның үлгісі көшуден кейін PI AF-тан жойылған болуы мүмкін). Ештеңе оқылмады және ештеңе жойылмады; басқа вьюді немесе үлгінің өзін таңдаңыз.'),
    (N'err.ECR-INT-0422.templateAttributesRequired', N'ru', N'Запрос по шаблону {template} источника {dataSource} не называет ни одного атрибута: сначала сопоставьте хотя бы одно поле этой сущности.'),
    (N'err.ECR-INT-0422.templateAttributesRequired', N'kz', N'{dataSource} көзінің {template} үлгісі бойынша сұрауда бірде-бір атрибут аталмаған: алдымен осы нысанның кемінде бір өрісін сәйкестендіріңіз.'),
    (N'err.ECR-INT-0422.sourceRowKeyMissing', N'ru', N'В строке вью или шаблона нет значения атрибута ключа: строка пропущена, исчезнувшие записи в этом прогоне не определяются.'),
    (N'err.ECR-INT-0422.sourceRowKeyMissing', N'kz', N'Вью немесе үлгі жолында кілт атрибутының мәні жоқ: жол өткізілді, жоғалған жазбалар бұл іске қосуда анықталмайды.'),
    (N'jobs.sourceRowsKeyMissing', N'ru', N'У {count} событий нет значения атрибута ключа {attribute}: они пропущены, исчезнувшие события в этом прогоне не определяются.'),
    (N'jobs.sourceRowsKeyMissing', N'kz', N'{count} оқиғада {attribute} кілт атрибутының мәні жоқ: олар өткізілді, жоғалған оқиғалар бұл іске қосуда анықталмайды.'),
    (N'coverageEvents.sourceViewMissing', N'ru', N'Вью {view} нет в PI (её шаблон мог быть удалён после перехода): ничего не прочитано и не удалено. Выберите другую вью или сам шаблон.'),
    (N'coverageEvents.sourceViewMissing', N'kz', N'PI-да {view} вьюі жоқ (оның үлгісі көшуден кейін жойылған болуы мүмкін): ештеңе оқылмады және жойылмады. Басқа вьюді немесе үлгінің өзін таңдаңыз.'),
    (N'err.ECR-INT-0422.sourceRowKeyDuplicate', N'ru', N'В нескольких строках вью или шаблона одно значение атрибута ключа: строки пропущены, исчезнувшие записи в этом прогоне не определяются. Сделайте значения ключа уникальными в PI AF.'),
    (N'err.ECR-INT-0422.sourceRowKeyDuplicate', N'kz', N'Вью немесе үлгінің бірнеше жолында кілт атрибутының мәні бірдей: жолдар өткізілді, жоғалған жазбалар бұл іске қосуда анықталмайды. PI AF-та кілт мәндерін бірегей етіңіз.'),
    (N'coverageEvents.sourceRowKeyDuplicate', N'ru', N'У событий {ids} одно значение {key} атрибута ключа {attribute}: ни одно не записано, исчезнувшие события в этом прогоне не определяются. Сделайте значения ключа уникальными в PI AF.'),
    (N'coverageEvents.sourceRowKeyDuplicate', N'kz', N'{ids} оқиғаларында {attribute} кілт атрибутының мәні бірдей ({key}): ешқайсысы жазылмады, жоғалған оқиғалар бұл іске қосуда анықталмайды. PI AF-та кілт мәндерін бірегей етіңіз.'),
    (N'piflow.keyAttribute', N'ru', N'Атрибут ключа'),
    (N'piflow.keyAttribute', N'kz', N'Кілт атрибуты'),
    (N'piflow.keyAttributePlaceholder', N'ru', N'например, IssueId'),
    (N'piflow.keyAttributePlaceholder', N'kz', N'мысалы, IssueId'),
    (N'piflow.keyAttributeHint', N'ru', N'Атрибут, значение которого определяет один и тот же элемент или событие между прогонами. Пусто — сопоставление по ID PI; задайте, если ID в PI меняются (например, после переезда сервера).'),
    (N'piflow.keyAttributeHint', N'kz', N'Мәні іске қосулар арасында бір элементті немесе оқиғаны анықтайтын атрибут. Бос — PI ID бойынша сәйкестендіру; PI-дағы ID өзгерсе (мысалы, серверді көшіргеннен кейін) толтырыңыз.'),
    (N'piflow.keyAttributeEdit', N'ru', N'Ключ'),
    (N'piflow.keyAttributeEdit', N'kz', N'Кілт'),
    (N'piflow.keyAttributeByPiId', N'ru', N'по ID PI'),
    (N'piflow.keyAttributeByPiId', N'kz', N'PI ID бойынша'),
    (N'piflow.keyAttributeTitle', N'ru', N'Атрибут ключа — {entity}'),
    (N'piflow.keyAttributeTitle', N'kz', N'Кілт атрибуты — {entity}'),
    (N'piflow.keyAttributeSaved', N'ru', N'Атрибут ключа сохранён.'),
    (N'piflow.keyAttributeSaved', N'kz', N'Кілт атрибуты сақталды.'),
    (N'integrationAudit.keyAttributeChanged', N'ru', N'Атрибут ключа сущности сбора «{entity}»: {attribute}.'),
    (N'integrationAudit.keyAttributeChanged', N'kz', N'«{entity}» жинау нысанының кілт атрибуты: {attribute}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- Розклад для вʼюхи тепер дозволено (AC-7): відмова лишилась лише атрибуту шаблону подій — текст відмови змінено.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'en',
     N'"{code}" ({kind}) is not collected on a schedule: templates, views and event templates are read by registry or event sync. Choose an element attribute or a template attribute.',
     N'"{code}" ({kind}) is not collected on a schedule: an event template attribute is a column of its event template and is read together with it. Schedule the event template instead.'),
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'ru',
     N'«{code}» ({kind}) не собирается по расписанию: шаблон, вью и шаблон событий читаются синхронизацией справочника или событий. Выберите атрибут элемента или атрибут шаблона.',
     N'«{code}» ({kind}) не собирается по расписанию: атрибут шаблона событий — колонка своего шаблона событий и читается вместе с ним. Задайте расписание для шаблона событий.'),
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'kz',
     N'«{code}» ({kind}) кесте бойынша жиналмайды: үлгі, вью және оқиғалар үлгісі анықтамалық немесе оқиғалар синхрондауымен оқылады. Элемент атрибутын немесе үлгі атрибутын таңдаңыз.',
     N'«{code}» ({kind}) кесте бойынша жиналмайды: оқиғалар үлгісінің атрибуты — өз оқиғалар үлгісінің бағаны және онымен бірге оқылады. Кестені оқиғалар үлгісіне орнатыңыз.'),
    (N'piflow.kindTemplateViewHint', N'en',
     N'A PI SQL Client view over a template: rows are elements or event frames, columns are attributes. Shown for reference; reading data from views is configured separately.',
     N'A PI SQL Client view over a template: rows are elements or event frames, columns are attributes. Add it to read its rows by registry or event sync; set a key attribute to match rows by business key.'),
    (N'piflow.kindTemplateViewHint', N'ru',
     N'Представление PI SQL Client над шаблоном: строки — элементы или события, колонки — атрибуты. Показано для справки; чтение данных из представлений настраивается отдельно.',
     N'Представление PI SQL Client над шаблоном: строки — элементы или события, колонки — атрибуты. Добавьте его, чтобы читать строки синхронизацией справочника или событий; задайте атрибут ключа, чтобы сопоставлять строки по бизнес-ключу.'),
    (N'piflow.kindTemplateViewHint', N'kz',
     N'Үлгі үстіндегі PI SQL Client көрінісі: жолдар — элементтер немесе оқиғалар, бағандар — атрибуттар. Анықтама үшін көрсетілген; көріністерден деректерді оқу бөлек бапталады.',
     N'Үлгі үстіндегі PI SQL Client көрінісі: жолдар — элементтер немесе оқиғалар, бағандар — атрибуттар. Жолдарын анықтамалық немесе оқиғалар синхрондауымен оқу үшін қосыңыз; жолдарды бизнес-кілт бойынша сәйкестендіру үшін кілт атрибутын орнатыңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PIFLOW:views ── кінець секції ──
