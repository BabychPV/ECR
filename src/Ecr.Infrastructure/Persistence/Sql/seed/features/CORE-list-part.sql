-- CORE:list-part ── ru/kz: one line for every list that shows a part ──
-- kz is a working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'common.listPart', N'ru', N'Показано {shown} из {total}.'),
    (N'common.listPart', N'kz', N'{total} ішінен {shown} көрсетілген.'),
    (N'common.listPartNarrow', N'ru', N'Уточните поиск, чтобы найти остальное.'),
    (N'common.listPartNarrow', N'kz', N'Қалғанын табу үшін іздеуді нақтылаңыз.'),
    (N'myTasks.projectTasks.archivePart', N'ru', N'Проверены завершённые проекты: {shown} из {total}. Остальные откройте в списке проектов.'),
    (N'myTasks.projectTasks.archivePart', N'kz', N'Аяқталған жобалар тексерілді: {total} ішінен {shown}. Қалғандарын жобалар тізімінен ашыңыз.'),
    (N'myTasks.projectTasks.activationPart', N'ru', N'Проверены черновики проектов нового года: {shown} из {total}. Остальные откройте в списке проектов.'),
    (N'myTasks.projectTasks.activationPart', N'kz', N'Жаңа жыл жобаларының қаралған жобалық нұсқалары: {total} ішінен {shown}. Қалғандарын жобалар тізімінен ашыңыз.'),
    (N'jobs.staleDocuments.projectsPart', N'ru', N'Проверены проекты: {shown} из {total}. Документы остальных проектов ищите в списке документов.'),
    (N'jobs.staleDocuments.projectsPart', N'kz', N'Жобалар тексерілді: {total} ішінен {shown}. Қалған жобалардың құжаттарын құжаттар тізімінен іздеңіз.'),
    (N'jobs.staleDocuments.periodsPart', N'ru', N'Проверены последние открытые месяцы: {shown} из {total}. Более ранние месяцы смотрите в списке документов.'),
    (N'jobs.staleDocuments.periodsPart', N'kz', N'Соңғы ашық айлар тексерілді: {total} ішінен {shown}. Бұрынғы айларды құжаттар тізімінен қараңыз.'),
    (N'notifications.digest.more', N'ru', N'Здесь только первые {shown}, было больше. Полный список — на странице «Задачи».'),
    (N'notifications.digest.more', N'kz', N'Мұнда тек алғашқы {shown}, бұдан көп болды. Толық тізім — «Тапсырмалар» бетінде.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CORE:list-part ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'common.listPart', N'en', N'{shown} of {total} shown.', 1),
    (N'common.listPartNarrow', N'en', N'Narrow the search to find the rest.', 1),
    (N'myTasks.projectTasks.archivePart', N'en', N'Ended projects checked: {shown} of {total}. Open the others in the list of projects.', 1),
    (N'myTasks.projectTasks.activationPart', N'en', N'Draft projects of the next year checked: {shown} of {total}. Open the others in the list of projects.', 1),
    (N'jobs.staleDocuments.projectsPart', N'en', N'Projects checked: {shown} of {total}. Look for documents of the other projects in the list of documents.', 1),
    (N'jobs.staleDocuments.periodsPart', N'en', N'Latest open months checked: {shown} of {total}. See the earlier months in the list of documents.', 1),
    (N'notifications.digest.more', N'en', N'Only the first {shown} are listed here, there were more. The full list is on the Jobs page.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
