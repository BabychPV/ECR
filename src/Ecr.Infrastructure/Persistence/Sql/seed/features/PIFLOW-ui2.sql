-- PIFLOW:ui2 ── PI-FLOW ui2: види наявних сутностей, перекласифікація, маркер «показано перші N», шаблон перед атрибутом ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piflow.kindEventTemplateAttribute', N'en', N'Event template attribute', 1),
    (N'piflow.kindEventTemplateAttributeHint', N'en', N'An attribute of an event frame template. It is read together with its event template.', 1),
    (N'piflow.kindUnclassified', N'en', N'Not classified', 1),
    (N'piflow.kindUnclassifiedHint', N'en', N'The kind of this entity is not known yet (it was added before kinds existed). Use "Classify existing entities" to set it.', 1),
    (N'piflow.truncated', N'en', N'Showing the first {count}; refine the search to see the rest.', 1),
    (N'piflow.addTemplateFirst', N'en', N'Add the template ‹{template}› itself first.', 1),
    (N'piflow.reclassifyButton', N'en', N'Classify existing entities', 1),
    (N'piflow.reclassifyHint', N'en', N'Sets the kind (element, template, attribute, event template) for entities added before kinds existed. Shows what would change first; nothing is written until you confirm.', 1),
    (N'piflow.reclassifyTitle', N'en', N'Classify existing entities', 1),
    (N'piflow.reclassifyIntro', N'en', N'Preview of the changes. Entities already classified are not touched; no new entities are created.', 1),
    (N'piflow.reclassifyEmpty', N'en', N'No entities to classify.', 1),
    (N'piflow.reclassifyColCode', N'en', N'Code', 1),
    (N'piflow.reclassifyColChange', N'en', N'Was → will be', 1),
    (N'piflow.reclassifyColReason', N'en', N'Why', 1),
    (N'piflow.reclassifyApply', N'en', N'Apply', 1),
    (N'piflow.reclassifyDone', N'en', N'Entities classified: {count}.', 1),
    (N'piflow.reasonEventMap', N'en', N'It has an event map, so it is an event template.', 1),
    (N'piflow.reasonElementTemplate', N'en', N'It is a template of elements in the PI catalog.', 1),
    (N'piflow.reasonElementAttribute', N'en', N'It is an attribute of an element in the PI catalog.', 1),
    (N'piflow.reasonStaysElement', N'en', N'It stays an element.', 1),
    (N'piflow.reasonCatalogUnavailable', N'en', N'The PI catalog could not be read; the kind is left as is. Try again later.', 1),
    (N'piflow.reasonConflict', N'en', N'The target pair is already taken by another entity; left as is.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piflow.kindEventTemplateAttribute', N'ru', N'Атрибут шаблона событий'),
    (N'piflow.kindEventTemplateAttribute', N'kz', N'Оқиғалар үлгісінің атрибуты'),
    (N'piflow.kindEventTemplateAttributeHint', N'ru', N'Атрибут шаблона событий. Читается вместе со своим шаблоном событий.'),
    (N'piflow.kindEventTemplateAttributeHint', N'kz', N'Оқиғалар үлгісінің атрибуты. Өз оқиғалар үлгісімен бірге оқылады.'),
    (N'piflow.kindUnclassified', N'ru', N'Не классифицирована'),
    (N'piflow.kindUnclassified', N'kz', N'Жіктелмеген'),
    (N'piflow.kindUnclassifiedHint', N'ru', N'Вид этой сущности пока неизвестен (она заведена до появления видов). Нажмите «Классифицировать существующие сущности», чтобы определить его.'),
    (N'piflow.kindUnclassifiedHint', N'kz', N'Бұл нысанның түрі әлі белгісіз (түрлер пайда болғанға дейін қосылған). Оны анықтау үшін «Бар нысандарды жіктеу» батырмасын басыңыз.'),
    (N'piflow.truncated', N'ru', N'Показаны первые {count}; уточните поиск, чтобы увидеть остальные.'),
    (N'piflow.truncated', N'kz', N'Алғашқы {count} көрсетілді; қалғандарын көру үшін іздеуді нақтылаңыз.'),
    (N'piflow.addTemplateFirst', N'ru', N'Сначала добавьте сам шаблон ‹{template}›.'),
    (N'piflow.addTemplateFirst', N'kz', N'Алдымен ‹{template}› үлгісінің өзін қосыңыз.'),
    (N'piflow.reclassifyButton', N'ru', N'Классифицировать существующие сущности'),
    (N'piflow.reclassifyButton', N'kz', N'Бар нысандарды жіктеу'),
    (N'piflow.reclassifyHint', N'ru', N'Задаёт вид (элемент, шаблон, атрибут, шаблон событий) для сущностей, заведённых до появления видов. Сначала показывает, что изменится; ничего не записывается, пока вы не подтвердите.'),
    (N'piflow.reclassifyHint', N'kz', N'Түрлер пайда болғанға дейін қосылған нысандарға түр (элемент, үлгі, атрибут, оқиғалар үлгісі) тағайындайды. Алдымен нені өзгертетінін көрсетеді; растағанша ештеңе жазылмайды.'),
    (N'piflow.reclassifyTitle', N'ru', N'Классификация существующих сущностей'),
    (N'piflow.reclassifyTitle', N'kz', N'Бар нысандарды жіктеу'),
    (N'piflow.reclassifyIntro', N'ru', N'Предпросмотр изменений. Уже классифицированные сущности не меняются; новые не создаются.'),
    (N'piflow.reclassifyIntro', N'kz', N'Өзгерістерді алдын ала қарау. Жіктелген нысандар өзгермейді; жаңалары жасалмайды.'),
    (N'piflow.reclassifyEmpty', N'ru', N'Нет сущностей для классификации.'),
    (N'piflow.reclassifyEmpty', N'kz', N'Жіктейтін нысандар жоқ.'),
    (N'piflow.reclassifyColCode', N'ru', N'Код'),
    (N'piflow.reclassifyColCode', N'kz', N'Коды'),
    (N'piflow.reclassifyColChange', N'ru', N'Было → станет'),
    (N'piflow.reclassifyColChange', N'kz', N'Болды → болады'),
    (N'piflow.reclassifyColReason', N'ru', N'Почему'),
    (N'piflow.reclassifyColReason', N'kz', N'Себебі'),
    (N'piflow.reclassifyApply', N'ru', N'Применить'),
    (N'piflow.reclassifyApply', N'kz', N'Қолдану'),
    (N'piflow.reclassifyDone', N'ru', N'Сущностей классифицировано: {count}.'),
    (N'piflow.reclassifyDone', N'kz', N'Жіктелген нысандар: {count}.'),
    (N'piflow.reasonEventMap', N'ru', N'У неё есть карта событий, значит это шаблон событий.'),
    (N'piflow.reasonEventMap', N'kz', N'Оның оқиғалар картасы бар, демек бұл оқиғалар үлгісі.'),
    (N'piflow.reasonElementTemplate', N'ru', N'Это шаблон элементов в каталоге PI.'),
    (N'piflow.reasonElementTemplate', N'kz', N'Бұл PI каталогындағы элементтер үлгісі.'),
    (N'piflow.reasonElementAttribute', N'ru', N'Это атрибут элемента в каталоге PI.'),
    (N'piflow.reasonElementAttribute', N'kz', N'Бұл PI каталогындағы элементтің атрибуты.'),
    (N'piflow.reasonStaysElement', N'ru', N'Остаётся элементом.'),
    (N'piflow.reasonStaysElement', N'kz', N'Элемент болып қалады.'),
    (N'piflow.reasonCatalogUnavailable', N'ru', N'Каталог PI не прочитался; вид оставлен как есть. Повторите позже.'),
    (N'piflow.reasonCatalogUnavailable', N'kz', N'PI каталогы оқылмады; түрі сол күйінде қалды. Кейінірек қайталаңыз.'),
    (N'piflow.reasonConflict', N'ru', N'Целевая пара уже занята другой сущностью; оставлено как есть.'),
    (N'piflow.reasonConflict', N'kz', N'Мақсатты жұп басқа нысанмен бос емес; сол күйінде қалды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIFLOW:ui2 ── кінець секції ──
