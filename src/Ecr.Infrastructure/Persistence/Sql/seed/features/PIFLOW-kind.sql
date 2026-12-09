-- PIFLOW:kind ── ru/kz D-597: вид сутності збору, власник атрибута (PI-FLOW-A2); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceEntityOwnerMissing', N'ru', N'Атрибут не существует сам по себе: сначала добавьте его владельца {owner} (шаблон) в подключение {dataSource}, затем атрибут.'),
    (N'err.ECR-REQ-0422.sourceEntityOwnerMissing', N'kz', N'Атрибут өздігінен болмайды: алдымен оның иесін {owner} (үлгі) {dataSource} қосылымына қосыңыз, содан кейін атрибутты.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIFLOW:kind ── кінець секції ──
-- PIFLOW:kind ── en D-597 ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.sourceEntityOwnerMissing', N'en', N'An attribute does not stand on its own: first add its owner {owner} (the template) to connection {dataSource}, then the attribute.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIFLOW:kind ── кінець секції ──
