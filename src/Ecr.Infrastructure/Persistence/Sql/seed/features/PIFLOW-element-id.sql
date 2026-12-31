-- PIFLOW:element-id ── all1217-pi-data-flow: ID елементів AF (імена не унікальні: два «1300-EDV-001») — звірка, вибір адміністратора, відмова збору за неоднозначним іменем ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0422.elementAmbiguous', N'en', N'Element name "{element}" matches several AF elements. Open "Element IDs" on the connection and choose the element.', 1),
    (N'err.ECR-REQ-0422.elementIdInvalid', N'en', N'The element of "{entity}" can only be chosen from the AF elements with the same name.', 1),
    (N'integrationAudit.elementIdResolved', N'en', N'AF element ID of collection entity "{entity}" ({connection}): {state}.', 1),
    (N'piflow.elementIdsHint', N'en', N'AF element names are not unique: collection reads each element by its ID. Check and resolve IDs here.', 1),
    (N'piflow.elementIdsTitle', N'en', N'AF element IDs', 1),
    (N'piflow.elementIdsIntro', N'en', N'Collection reads each element by its AF ID; the name and path are shown for reference. Names used by several elements are not guessed: choose the element yourself.', 1),
    (N'piflow.elementIdsAmbiguous', N'en', N'{count} {count|name|names} {count|matches|match} several elements: choose the element in the row.', 1),
    (N'piflow.elementIdsEmpty', N'en', N'The connection has no element or element-attribute entities.', 1),
    (N'piflow.elementIdsApply', N'en', N'Save IDs', 1),
    (N'piflow.elementIdsDone', N'en', N'IDs updated: {count}', 1),
    (N'piflow.elementIdColState', N'en', N'Element ID', 1),
    (N'piflow.elementIdStateResolved', N'en', N'Resolved', 1),
    (N'piflow.elementIdStateAmbiguous', N'en', N'Several elements', 1),
    (N'piflow.elementIdStateNotFound', N'en', N'Not in source', 1),
    (N'piflow.elementIdStateUnresolved', N'en', N'Not checked', 1),
    (N'piflow.elementIdReasonResolved', N'en', N'ID already set', 1),
    (N'piflow.elementIdReasonToken', N'en', N'Chosen in the catalogue by ID', 1),
    (N'piflow.elementIdReasonUnique', N'en', N'One element with this name', 1),
    (N'piflow.elementIdReasonAmbiguous', N'en', N'Several elements with this name: choose one', 1),
    (N'piflow.elementIdReasonNotFound', N'en', N'No element with this name in the source', 1),
    (N'piflow.elementIdReasonNotSupported', N'en', N'The connection type has no element catalogue: read by name', 1),
    (N'piflow.elementIdChoose', N'en', N'Choose the "{name}" element', 1),
    (N'piflow.elementIdSave', N'en', N'Use this element', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0422.elementAmbiguous', N'ru', N'Имя элемента «{element}» совпадает у нескольких элементов AF. Откройте «ID элементов» на подключении и выберите элемент.'),
    (N'err.ECR-INT-0422.elementAmbiguous', N'kz', N'«{element}» элемент атауы бірнеше AF элементіне сәйкес келеді. Қосылымда «Элемент ID» ашып, элементті таңдаңыз.'),
    (N'err.ECR-REQ-0422.elementIdInvalid', N'ru', N'Элемент для «{entity}» выбирается только из элементов AF с тем же именем.'),
    (N'err.ECR-REQ-0422.elementIdInvalid', N'kz', N'«{entity}» элементі тек аттас AF элементтерінен таңдалады.'),
    (N'integrationAudit.elementIdResolved', N'ru', N'ID элемента AF сущности сбора «{entity}» ({connection}): {state}.'),
    (N'integrationAudit.elementIdResolved', N'kz', N'«{entity}» жинау нысанының AF элемент ID-і ({connection}): {state}.'),
    (N'piflow.elementIdsHint', N'ru', N'Имена элементов AF не уникальны: сбор читает элемент по его ID. Здесь — проверка и выбор ID.'),
    (N'piflow.elementIdsHint', N'kz', N'AF элемент атаулары бірегей емес: жинау элементті ID бойынша оқиды. Мұнда — ID тексеру және таңдау.'),
    (N'piflow.elementIdsTitle', N'ru', N'ID элементов AF'),
    (N'piflow.elementIdsTitle', N'kz', N'AF элемент ID'),
    (N'piflow.elementIdsIntro', N'ru', N'Сбор читает каждый элемент по ID AF; имя и путь — для показа. Имена, общие для нескольких элементов, не угадываются: выберите элемент сами.'),
    (N'piflow.elementIdsIntro', N'kz', N'Жинау әр элементті AF ID бойынша оқиды; атауы мен жолы — көрсету үшін. Бірнеше элементке ортақ атаулар болжанбайды: элементті өзіңіз таңдаңыз.'),
    (N'piflow.elementIdsAmbiguous', N'ru', N'{count} {count|имя совпадает|имени совпадают|имён совпадают} у нескольких элементов: выберите элемент в строке.'),
    (N'piflow.elementIdsAmbiguous', N'kz', N'{count} атау бірнеше элементке сәйкес: жолда элементті таңдаңыз.'),
    (N'piflow.elementIdsEmpty', N'ru', N'В подключении нет сущностей элементов или атрибутов элементов.'),
    (N'piflow.elementIdsEmpty', N'kz', N'Қосылымда элемент немесе элемент атрибуты нысандары жоқ.'),
    (N'piflow.elementIdsApply', N'ru', N'Сохранить ID'),
    (N'piflow.elementIdsApply', N'kz', N'ID сақтау'),
    (N'piflow.elementIdsDone', N'ru', N'ID обновлено: {count}'),
    (N'piflow.elementIdsDone', N'kz', N'ID жаңартылды: {count}'),
    (N'piflow.elementIdColState', N'ru', N'ID элемента'),
    (N'piflow.elementIdColState', N'kz', N'Элемент ID'),
    (N'piflow.elementIdStateResolved', N'ru', N'Определён'),
    (N'piflow.elementIdStateResolved', N'kz', N'Анықталды'),
    (N'piflow.elementIdStateAmbiguous', N'ru', N'Несколько элементов'),
    (N'piflow.elementIdStateAmbiguous', N'kz', N'Бірнеше элемент'),
    (N'piflow.elementIdStateNotFound', N'ru', N'Нет в источнике'),
    (N'piflow.elementIdStateNotFound', N'kz', N'Көзде жоқ'),
    (N'piflow.elementIdStateUnresolved', N'ru', N'Не проверен'),
    (N'piflow.elementIdStateUnresolved', N'kz', N'Тексерілмеген'),
    (N'piflow.elementIdReasonResolved', N'ru', N'ID уже задан'),
    (N'piflow.elementIdReasonResolved', N'kz', N'ID бұрын берілген'),
    (N'piflow.elementIdReasonToken', N'ru', N'Выбран в каталоге по ID'),
    (N'piflow.elementIdReasonToken', N'kz', N'Каталогта ID бойынша таңдалған'),
    (N'piflow.elementIdReasonUnique', N'ru', N'Один элемент с таким именем'),
    (N'piflow.elementIdReasonUnique', N'kz', N'Осы атаумен бір элемент'),
    (N'piflow.elementIdReasonAmbiguous', N'ru', N'Несколько элементов с таким именем: выберите один'),
    (N'piflow.elementIdReasonAmbiguous', N'kz', N'Осы атаумен бірнеше элемент: біреуін таңдаңыз'),
    (N'piflow.elementIdReasonNotFound', N'ru', N'В источнике нет элемента с таким именем'),
    (N'piflow.elementIdReasonNotFound', N'kz', N'Көзде осы атаумен элемент жоқ'),
    (N'piflow.elementIdReasonNotSupported', N'ru', N'У типа подключения нет каталога элементов: чтение по имени'),
    (N'piflow.elementIdReasonNotSupported', N'kz', N'Қосылым түрінде элемент каталогы жоқ: атау бойынша оқу'),
    (N'piflow.elementIdChoose', N'ru', N'Выберите элемент «{name}»'),
    (N'piflow.elementIdChoose', N'kz', N'«{name}» элементін таңдаңыз'),
    (N'piflow.elementIdSave', N'ru', N'Использовать этот элемент'),
    (N'piflow.elementIdSave', N'kz', N'Осы элементті қолдану')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
