-- PIFLOW:kind ── ru/kz D-597: вид сутності збору, власник атрибута (PI-FLOW-A2); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceEntityOwnerMissing', N'ru', N'Атрибут не существует сам по себе: сначала добавьте его владельца {owner} (шаблон) в подключение {dataSource}, затем атрибут.'),
    (N'err.ECR-REQ-0422.sourceEntityOwnerMissing', N'kz', N'Атрибут өздігінен болмайды: алдымен оның иесін {owner} (үлгі) {dataSource} қосылымына қосыңыз, содан кейін атрибутты.'),
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'ru', N'«{code}» ({kind}) не собирается по расписанию: шаблон, вью и шаблон событий читаются синхронизацией справочника или событий. Выберите атрибут элемента или атрибут шаблона.'),
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'kz', N'«{code}» ({kind}) кесте бойынша жиналмайды: үлгі, вью және оқиғалар үлгісі анықтамалық немесе оқиғалар синхрондауымен оқылады. Элемент атрибутын немесе үлгі атрибутын таңдаңыз.'),
    (N'jobs.collectionNothingToRead', N'ru', N'Нечего читать как точки: сущность вида {kind} читается синхронизацией справочника или событий (или у шаблона нет элементов).'),
    (N'jobs.collectionNothingToRead', N'kz', N'Нүкте ретінде оқитын ештеңе жоқ: {kind} түріндегі нысан анықтамалық немесе оқиғалар синхрондауымен оқылады (немесе үлгіде элементтер жоқ).'),
    (N'integrationAudit.sourceEntityReclassified', N'ru', N'Сущность сбора «{entity}» в подключении «{connection}» отнесена к виду {to} (было {from}).'),
    (N'integrationAudit.sourceEntityReclassified', N'kz', N'«{connection}» қосылымындағы «{entity}» жинау нысаны {to} түріне жатқызылды (бұрын {from}).')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIFLOW:kind ── кінець секції ──
-- PIFLOW:kind ── en D-597 ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceEntityOwnerMissing', N'en', N'An attribute does not stand on its own: first add its owner {owner} (the template) to connection {dataSource}, then the attribute.', 1),
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'en', N'"{code}" ({kind}) is not collected on a schedule: templates, views and event templates are read by registry or event sync. Choose an element attribute or a template attribute.', 1),
    (N'jobs.collectionNothingToRead', N'en', N'Nothing to read as points: an entity of kind {kind} is read by registry or event sync (or the template has no elements).', 1),
    (N'integrationAudit.sourceEntityReclassified', N'en', N'Collection entity "{entity}" in connection "{connection}" classified as {to} (was {from}).', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIFLOW:kind ── кінець секції ──
