-- PIFLOW:kind ── ru/kz D-597: вид сутності збору, власник атрибута (PI-FLOW-A2); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceEntityOwnerMissing', N'ru', N'Атрибут не существует сам по себе: сначала добавьте его владельца {owner} (шаблон) в подключение {dataSource}, затем атрибут.'),
    (N'err.ECR-REQ-0422.sourceEntityOwnerMissing', N'kz', N'Атрибут өздігінен болмайды: алдымен оның иесін {owner} (үлгі) {dataSource} қосылымына қосыңыз, содан кейін атрибутты.'),
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'ru', N'«{code}» ({kind}) не собирается по расписанию: атрибут шаблона событий — колонка своего шаблона событий и читается вместе с ним. Задайте расписание для шаблона событий.'),
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'kz', N'«{code}» ({kind}) кесте бойынша жиналмайды: оқиғалар үлгісінің атрибуты — өз оқиғалар үлгісінің бағаны және онымен бірге оқылады. Кестені оқиғалар үлгісіне орнатыңыз.'),
    (N'jobs.collectionNothingToRead', N'ru', N'Ничего не прочитано: эта сущность не связана ни с колонкой документа, ни со справочником, ни с событиями, или у её шаблона нет элементов.'),
    (N'jobs.collectionNothingToRead', N'kz', N'Ештеңе оқылмады: бұл нысан құжат бағанымен де, анықтамалықпен де, оқиғалармен де байланыстырылмаған немесе оның үлгісінде элементтер жоқ.'),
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
    (N'err.ECR-REQ-0422.sourceEntityNotCollectable', N'en', N'"{code}" ({kind}) is not collected on a schedule: an event template attribute is a column of its event template and is read together with it. Schedule the event template instead.', 1),
    (N'jobs.collectionNothingToRead', N'en', N'Nothing was read: this item is not linked to a document column, a registry or events, or its template has no elements.', 1),
    (N'integrationAudit.sourceEntityReclassified', N'en', N'Collection entity "{entity}" in connection "{connection}" classified as {to} (was {from}).', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIFLOW:kind ── кінець секції ──
