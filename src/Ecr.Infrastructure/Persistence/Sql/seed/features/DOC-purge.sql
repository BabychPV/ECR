-- DOC:purge ── en: видалення документа з усіма даними (✎ 29.11, картка document-purge; дзеркало PURGE-project-with-data) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-0409.purgeArchived',          N'en', N'Document {code} cannot be deleted: its data is archived (periods: {periods}) and the archive is immutable.', 1),
    (N'err.ECR-DOC-0409.purgeHasEventMap',       N'en', N'Document {code} cannot be deleted: source event maps point to it. Remove the maps in Sources first, then delete the document.', 1),
    (N'err.ECR-DOC-0409.purgeHasDependants',     N'en', N'Document {code} cannot be deleted: {count} other document(s) read its data ({dependants}). Remove the dependency first.', 1),
    (N'err.ECR-DOC-0409.purgeConcurrentChange',  N'en', N'The document changed while it was being deleted. Nothing was deleted — open the dialog again and repeat.', 1),
    (N'err.ECR-DOC-0422.purgeCodeMismatch',      N'en', N'The typed key does not match the document key {code}.', 1),
    (N'err.ECR-DOC-0422.purgeReasonRequired',    N'en', N'Enter a reason for deleting the document (up to {maxLength} characters): it goes to the security log.', 1),
    (N'documents.purge.menu',                    N'en', N'Delete document with data…', 1),
    (N'documents.purge.title',                   N'en', N'Delete document {code} with all data', 1),
    (N'documents.purge.loading',                 N'en', N'Counting what will be deleted...', 1),
    (N'documents.purge.irreversible',            N'en', N'This cannot be undone. The document and everything listed below are deleted permanently; the project {project} and its other documents stay. Only the security log keeps a summary.', 1),
    (N'documents.purge.counts',                  N'en', N'Cells: {cells} · calculation results: {results} · calculation runs: {runs} · issues: {issues} · approval events: {events} · sheet states: {states} · submission snapshots: {snapshots} · chat messages: {messages}', 1),
    (N'documents.purge.months',                  N'en', N'Periods with data: {months}', 1),
    (N'documents.purge.approvedMonths',          N'en', N'Approved periods that will be deleted without reopening: {months}', 1),
    (N'documents.purge.archived',                N'en', N'The document data is archived (periods: {periods}) — the archive is immutable, deletion is blocked.', 1),
    (N'documents.purge.eventMaps',               N'en', N'Source event maps point to this document — deletion is blocked. Remove the maps in Sources first.', 1),
    (N'documents.purge.dependants',              N'en', N'Other documents read this one — deletion is blocked:', 1),
    (N'documents.purge.typeCode',                N'en', N'Type the document key {code} to confirm', 1),
    (N'documents.purged',                        N'en', N'Document {code} and all its data were deleted', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:purge ── кінець секції ──

-- DOC:purge ── ru/kz: той самий діалог; en — порцією вище ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-0409.purgeArchived',         N'ru', N'Документ {code} нельзя удалить: его данные в архиве (периоды: {periods}), а архив неизменен.'),
    (N'err.ECR-DOC-0409.purgeArchived',         N'kz', N'{code} құжатын жою мүмкін емес: оның деректері мұрағатта (кезеңдер: {periods}), ал мұрағат өзгермейді.'),
    (N'err.ECR-DOC-0409.purgeHasEventMap',      N'ru', N'Документ {code} нельзя удалить: на него ссылаются карты событий источника. Сначала уберите карты в Sources, затем удалите документ.'),
    (N'err.ECR-DOC-0409.purgeHasEventMap',      N'kz', N'{code} құжатын жою мүмкін емес: оған дереккөз оқиғаларының карталары сілтейді. Алдымен карталарды Sources бөлімінде алып тастаңыз, содан кейін құжатты жойыңыз.'),
    (N'err.ECR-DOC-0409.purgeHasDependants',    N'ru', N'Документ {code} нельзя удалить: его данные читают другие документы ({count}: {dependants}). Сначала уберите зависимость.'),
    (N'err.ECR-DOC-0409.purgeHasDependants',    N'kz', N'{code} құжатын жою мүмкін емес: оның деректерін басқа құжаттар оқиды ({count}: {dependants}). Алдымен тәуелділікті алып тастаңыз.'),
    (N'err.ECR-DOC-0409.purgeConcurrentChange', N'ru', N'Документ изменился во время удаления. Ничего не удалено — откройте диалог заново и повторите.'),
    (N'err.ECR-DOC-0409.purgeConcurrentChange', N'kz', N'Құжат жою кезінде өзгерді. Ештеңе жойылған жоқ — диалогты қайта ашып, қайталаңыз.'),
    (N'err.ECR-DOC-0422.purgeCodeMismatch',     N'ru', N'Введённый ключ не совпадает с ключом документа {code}.'),
    (N'err.ECR-DOC-0422.purgeCodeMismatch',     N'kz', N'Енгізілген кілт {code} құжат кілтімен сәйкес келмейді.'),
    (N'err.ECR-DOC-0422.purgeReasonRequired',   N'ru', N'Укажите причину удаления документа (до {maxLength} символов): она попадёт в журнал безопасности.'),
    (N'err.ECR-DOC-0422.purgeReasonRequired',   N'kz', N'Құжатты жою себебін көрсетіңіз ({maxLength} таңбаға дейін): ол қауіпсіздік журналына түседі.'),
    (N'documents.purge.menu',                   N'ru', N'Удалить документ со всеми данными…'),
    (N'documents.purge.menu',                   N'kz', N'Құжатты барлық деректерімен жою…'),
    (N'documents.purge.title',                  N'ru', N'Удалить документ {code} со всеми данными'),
    (N'documents.purge.title',                  N'kz', N'{code} құжатын барлық деректерімен жою'),
    (N'documents.purge.loading',                N'ru', N'Подсчитываем, что будет удалено...'),
    (N'documents.purge.loading',                N'kz', N'Не жойылатынын есептеп жатырмыз...'),
    (N'documents.purge.irreversible',           N'ru', N'Это действие необратимо. Документ и всё перечисленное ниже удаляются навсегда; проект {project} и его другие документы остаются. Сводку сохраняет только журнал безопасности.'),
    (N'documents.purge.irreversible',           N'kz', N'Бұл әрекетті қайтару мүмкін емес. Құжат және төменде көрсетілгеннің бәрі біржола жойылады; {project} жобасы және оның басқа құжаттары қалады. Қорытындыны тек қауіпсіздік журналы сақтайды.'),
    (N'documents.purge.counts',                 N'ru', N'Ячейки: {cells} · результаты расчётов: {results} · прогоны расчётов: {runs} · проблемы: {issues} · события согласования: {events} · состояния листов: {states} · срезы подачи: {snapshots} · сообщения чата: {messages}'),
    (N'documents.purge.counts',                 N'kz', N'Ұяшықтар: {cells} · есептеу нәтижелері: {results} · есептеу жүрістері: {runs} · мәселелер: {issues} · келісу оқиғалары: {events} · парақ күйлері: {states} · ұсыну кесінділері: {snapshots} · чат хабарлары: {messages}'),
    (N'documents.purge.months',                 N'ru', N'Периоды с данными: {months}'),
    (N'documents.purge.months',                 N'kz', N'Деректері бар кезеңдер: {months}'),
    (N'documents.purge.approvedMonths',         N'ru', N'Утверждённые периоды, которые будут удалены без возврата: {months}'),
    (N'documents.purge.approvedMonths',         N'kz', N'Қайтарусыз жойылатын бекітілген кезеңдер: {months}'),
    (N'documents.purge.archived',               N'ru', N'Данные документа в архиве (периоды: {periods}) — архив неизменен, удаление заблокировано.'),
    (N'documents.purge.archived',               N'kz', N'Құжат деректері мұрағатта (кезеңдер: {periods}) — мұрағат өзгермейді, жою бұғатталған.'),
    (N'documents.purge.eventMaps',              N'ru', N'На этот документ ссылаются карты событий источника — удаление заблокировано. Сначала уберите карты в Sources.'),
    (N'documents.purge.eventMaps',              N'kz', N'Бұл құжатқа дереккөз оқиғаларының карталары сілтейді — жою бұғатталған. Алдымен карталарды Sources бөлімінде алып тастаңыз.'),
    (N'documents.purge.dependants',             N'ru', N'Этот документ читают другие документы — удаление заблокировано:'),
    (N'documents.purge.dependants',             N'kz', N'Бұл құжатты басқа құжаттар оқиды — жою бұғатталған:'),
    (N'documents.purge.typeCode',               N'ru', N'Для подтверждения введите ключ документа {code}'),
    (N'documents.purge.typeCode',               N'kz', N'Растау үшін {code} құжат кілтін енгізіңіз'),
    (N'documents.purged',                       N'ru', N'Документ {code} и все его данные удалены'),
    (N'documents.purged',                       N'kz', N'{code} құжаты және оның барлық деректері жойылды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC:purge ── кінець секції ──
