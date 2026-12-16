-- SRC:entity-active ── fx-source-entity-active-toggle: окрема сутність збору вмикається й вимикається з інтерфейсу ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'sources.entityActive.deactivate', N'en', N'Switch off', 1),
    (N'sources.entityActive.activate', N'en', N'Switch on', 1),
    (N'sources.entityActive.deactivated', N'en', N'Collection entity "{entity}" switched off: it is no longer collected.', 1),
    (N'sources.entityActive.activated', N'en', N'Collection entity "{entity}" switched on: collection resumes on its schedule.', 1),
    (N'sources.entityActive.confirmTitle', N'en', N'Switch off "{entity}"?', 1),
    (N'sources.entityActive.confirmCalc', N'en', N'Calculation {calc} reads this entity. While it is switched off, the calculation gets no new data from the source; switch the entity on again to resume.', 1),
    (N'sources.entityActive.collectDisabled', N'en', N'The entity is switched off: nothing is collected from it. Switch it on to read.', 1),
    (N'integrationAudit.sourceEntityDeactivated', N'en', N'Collection entity "{entity}" switched off.', 1),
    (N'integrationAudit.sourceEntityActivated', N'en', N'Collection entity "{entity}" switched on.', 1),
    (N'err.ECR-CALC-0409.calcSubjectSourceEntityInactive', N'en', N'Calculation {code} is not synchronised: its source entity {entity} is switched off. Switch the entity on in Sources to resume.', 1),
    (N'jobs.collectionEntityInactive', N'en', N'Entity {sourceEntityId}: skipped, the entity is switched off', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'sources.entityActive.deactivate', N'ru', N'Выключить'),
    (N'sources.entityActive.deactivate', N'kz', N'Өшіру'),
    (N'sources.entityActive.activate', N'ru', N'Включить'),
    (N'sources.entityActive.activate', N'kz', N'Қосу'),
    (N'sources.entityActive.deactivated', N'ru', N'Сущность сбора «{entity}» выключена: она больше не собирается.'),
    (N'sources.entityActive.deactivated', N'kz', N'«{entity}» жинау нысаны өшірілді: ол енді жиналмайды.'),
    (N'sources.entityActive.activated', N'ru', N'Сущность сбора «{entity}» включена: сбор возобновится по расписанию.'),
    (N'sources.entityActive.activated', N'kz', N'«{entity}» жинау нысаны қосылды: жинау кесте бойынша жалғасады.'),
    (N'sources.entityActive.confirmTitle', N'ru', N'Выключить «{entity}»?'),
    (N'sources.entityActive.confirmTitle', N'kz', N'«{entity}» өшірілсін бе?'),
    (N'sources.entityActive.confirmCalc', N'ru', N'Расчёт {calc} читает эту сущность. Пока она выключена, расчёт не получает новых данных из источника; чтобы возобновить, включите сущность снова.'),
    (N'sources.entityActive.confirmCalc', N'kz', N'{calc} есебі осы нысанды оқиды. Ол өшірулі тұрғанда есеп көзден жаңа деректер алмайды; жалғастыру үшін нысанды қайта қосыңыз.'),
    (N'sources.entityActive.collectDisabled', N'ru', N'Сущность выключена: из неё ничего не собирается. Включите её, чтобы читать.'),
    (N'sources.entityActive.collectDisabled', N'kz', N'Нысан өшірулі: одан ештеңе жиналмайды. Оқу үшін оны қосыңыз.'),
    (N'integrationAudit.sourceEntityDeactivated', N'ru', N'Сущность сбора «{entity}» выключена.'),
    (N'integrationAudit.sourceEntityDeactivated', N'kz', N'«{entity}» жинау нысаны өшірілді.'),
    (N'integrationAudit.sourceEntityActivated', N'ru', N'Сущность сбора «{entity}» включена.'),
    (N'integrationAudit.sourceEntityActivated', N'kz', N'«{entity}» жинау нысаны қосылды.'),
    (N'err.ECR-CALC-0409.calcSubjectSourceEntityInactive', N'ru', N'Расчёт {code} не синхронизируется: его сущность источника {entity} выключена. Включите сущность в «Источниках», чтобы возобновить.'),
    (N'err.ECR-CALC-0409.calcSubjectSourceEntityInactive', N'kz', N'{code} есебі синхрондалмайды: оның {entity} көз нысаны өшірулі. Жалғастыру үшін нысанды «Көздер» бөлімінде қосыңыз.'),
    (N'jobs.collectionEntityInactive', N'ru', N'Сущность {sourceEntityId}: пропуск, сущность выключена'),
    (N'jobs.collectionEntityInactive', N'kz', N'{sourceEntityId} нысаны: өткізілді, нысан өшірулі')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SRC:entity-active ── кінець секції ──
