-- HEALTH:registry-uses -- check `registryuses` on /health/ready: published versions whose registries could not be read
-- (`RegistryUsesHealthCheck`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.registryuses',  N'en', N'Registries read by published versions', 1),
    (N'health.registryuses.ok',     N'en', N'No published version is known whose registries could not be read.', 1),
    (N'health.registryuses.unread', N'en', N'Published versions whose registries could not be read: {count}. If such a registry changes, their periods are not marked out of date: recalculate their documents by hand after the change, or publish a new version of the template or methodology. The service log names the versions and the reason at every start.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.check.registryuses',  N'ru', N'Справочники, которые читают опубликованные версии'),
    (N'health.check.registryuses',  N'kz', N'Жарияланған нұсқалар оқитын анықтамалықтар'),
    (N'health.registryuses.ok',     N'ru', N'Опубликованных версий, справочники которых не удалось прочитать, нет.'),
    (N'health.registryuses.ok',     N'kz', N'Анықтамалықтары оқылмаған жарияланған нұсқалар жоқ.'),
    (N'health.registryuses.unread', N'ru', N'Опубликованные версии, справочники которых не удалось прочитать: {count}. Если такой справочник изменится, их периоды не будут отмечены как устаревшие: после изменения пересчитайте их документы вручную или опубликуйте новую версию шаблона либо методологии. Версии и причину служба пишет в журнал при каждом запуске.'),
    (N'health.registryuses.unread', N'kz', N'Анықтамалықтары оқылмаған жарияланған нұсқалар: {count}. Мұндай анықтамалық өзгерсе, олардың кезеңдері ескірген деп белгіленбейді: өзгерістен кейін құжаттарын қолмен қайта есептеңіз немесе үлгінің не әдістеменің жаңа нұсқасын жариялаңыз. Нұсқалар мен себебін қызмет әр іске қосылғанда журналға жазады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
