-- PIFLOW:data-flow-v2 ── all1217-pi-data-flow: дерево AF у майстрі «Add PI data», закріплене обране з повним шляхом, реальні значення шаблону, «звідки дані» на методології (людина 17.12) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piflow2.expand', N'en', N'Open {name}', 1),
    (N'piflow2.collapse', N'en', N'Close {name}', 1),
    (N'piflow2.templateAttributes', N'en', N'Attributes of the template ({count}) — the same for every element', 1),
    (N'piflow2.templateElements', N'en', N'Elements of the template ({count} loaded)', 1),
    (N'piflow2.nodeTruncated', N'en', N'PI returned more rows than shown — narrow the search.', 1),
    (N'piflow2.nameRepeats', N'en', N'· name repeats in AF — see the full path above', 1),
    (N'piflow2.chosenNone', N'en', N'Nothing chosen yet: pick a template, an element or an attribute below.', 1),
    (N'piflow2.chosenClear', N'en', N'Clear', 1),
    (N'piflow2.pathLoading', N'en', N'Reading the full AF path…', 1),
    (N'piflow2.pathUnknown', N'en', N'PI did not return the AF path of this element.', 1),
    (N'piflow2.pathAlso', N'en', N'Also in AF at: {paths}', 1),
    (N'piflow2.attributeGoesWithTemplate', N'en', N'An attribute does not go alone: ECR takes the template {template} and reads this attribute for its elements', 1),
    (N'piflow2.realValues', N'en', N'Real values from PI (current, read-only)', 1),
    (N'piflow2.realValuesHint', N'en', N'The same template query the collection will use. The chosen attribute is the first column; a chosen element shows only its row.', 1),
    (N'piflow2.noAttributes', N'en', N'The template has no attributes in PI — nothing to read.', 1),
    (N'piflow2.whereFrom', N'en', N'Where the data comes from', 1),
    (N'piflow2.fromDocument', N'en', N'Entered in the document or calculated', 1),
    (N'piflow2.fromSource', N'en', N'From {source}', 1),
    (N'piflow2.streamsTitle', N'en', N'Calculation streams of this methodology', 1),
    (N'piflow2.streamFrom', N'en', N'{stream} ← {source}', 1),
    (N'piflow2.streamOwnQuery', N'en', N'{stream} ← {source} (own query of the stream)', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piflow2.expand', N'ru', N'Раскрыть {name}'),
    (N'piflow2.expand', N'kz', N'{name} ашу'),
    (N'piflow2.collapse', N'ru', N'Свернуть {name}'),
    (N'piflow2.collapse', N'kz', N'{name} жабу'),
    (N'piflow2.templateAttributes', N'ru', N'Атрибуты шаблона ({count}) — одинаковые у всех элементов'),
    (N'piflow2.templateAttributes', N'kz', N'Үлгі атрибуттары ({count}) — барлық элементте бірдей'),
    (N'piflow2.templateElements', N'ru', N'Элементы шаблона (загружено {count})'),
    (N'piflow2.templateElements', N'kz', N'Үлгі элементтері ({count} жүктелді)'),
    (N'piflow2.nodeTruncated', N'ru', N'PI вернул больше строк, чем показано, — уточните поиск.'),
    (N'piflow2.nodeTruncated', N'kz', N'PI көрсетілгеннен көп жол қайтарды — іздеуді нақтылаңыз.'),
    (N'piflow2.nameRepeats', N'ru', N'· имя повторяется в AF — см. полный путь вверху'),
    (N'piflow2.nameRepeats', N'kz', N'· атау AF-та қайталанады — жоғарыдағы толық жолды қараңыз'),
    (N'piflow2.chosenNone', N'ru', N'Пока ничего не выбрано: выберите шаблон, элемент или атрибут ниже.'),
    (N'piflow2.chosenNone', N'kz', N'Әзірге ештеңе таңдалмады: төменнен үлгіні, элементті немесе атрибутты таңдаңыз.'),
    (N'piflow2.chosenClear', N'ru', N'Сбросить'),
    (N'piflow2.chosenClear', N'kz', N'Тазарту'),
    (N'piflow2.pathLoading', N'ru', N'Читаем полный путь AF…'),
    (N'piflow2.pathLoading', N'kz', N'AF толық жолы оқылуда…'),
    (N'piflow2.pathUnknown', N'ru', N'PI не вернул путь AF этого элемента.'),
    (N'piflow2.pathUnknown', N'kz', N'PI бұл элементтің AF жолын қайтармады.'),
    (N'piflow2.pathAlso', N'ru', N'Также в AF: {paths}'),
    (N'piflow2.pathAlso', N'kz', N'Сондай-ақ AF-та: {paths}'),
    (N'piflow2.attributeGoesWithTemplate', N'ru', N'Атрибут не ходит сам: ECR берёт шаблон {template} и читает этот атрибут для его элементов'),
    (N'piflow2.attributeGoesWithTemplate', N'kz', N'Атрибут жеке жүрмейді: ECR {template} үлгісін алып, осы атрибутты оның элементтері үшін оқиды'),
    (N'piflow2.realValues', N'ru', N'Реальные значения из PI (текущие, только чтение)'),
    (N'piflow2.realValues', N'kz', N'PI-дан нақты мәндер (ағымдағы, тек оқу)'),
    (N'piflow2.realValuesHint', N'ru', N'Тот же запрос по шаблону, которым будет читать сбор. Выбранный атрибут — первая колонка; для выбранного элемента — только его строка.'),
    (N'piflow2.realValuesHint', N'kz', N'Жинау қолданатын үлгі бойынша сол сұрау. Таңдалған атрибут — бірінші баған; таңдалған элемент үшін — тек оның жолы.'),
    (N'piflow2.noAttributes', N'ru', N'У шаблона нет атрибутов в PI — читать нечего.'),
    (N'piflow2.noAttributes', N'kz', N'Үлгінің PI-да атрибуттары жоқ — оқитын ештеңе жоқ.'),
    (N'piflow2.whereFrom', N'ru', N'Откуда данные'),
    (N'piflow2.whereFrom', N'kz', N'Деректер қайдан'),
    (N'piflow2.fromDocument', N'ru', N'Вводится в документе или рассчитывается'),
    (N'piflow2.fromDocument', N'kz', N'Құжатта енгізіледі немесе есептеледі'),
    (N'piflow2.fromSource', N'ru', N'Из {source}'),
    (N'piflow2.fromSource', N'kz', N'{source} көзінен'),
    (N'piflow2.streamsTitle', N'ru', N'Потоки расчёта этой методологии'),
    (N'piflow2.streamsTitle', N'kz', N'Осы әдістеменің есептеу ағындары'),
    (N'piflow2.streamFrom', N'ru', N'{stream} ← {source}'),
    (N'piflow2.streamFrom', N'kz', N'{stream} ← {source}'),
    (N'piflow2.streamOwnQuery', N'ru', N'{stream} ← {source} (собственный запрос потока)'),
    (N'piflow2.streamOwnQuery', N'kz', N'{stream} ← {source} (ағынның өз сұрауы)')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIFLOW:data-flow-v2 ── кінець секції ──
