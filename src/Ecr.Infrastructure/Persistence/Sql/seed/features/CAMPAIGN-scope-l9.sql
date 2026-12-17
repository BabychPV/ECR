-- CAMPAIGN:scope-l9 ── ✎ F-6 (нічний прогін L9, 16.12): підсумки кампанії (вердикт, чипи, смуга потоку) описують ОБСЯГ —
-- період ∩ вибраний проєкт ∩ пошук (GetCampaignDocumentsHandler). Рядок під шапкою називає цей обсяг; без проєкту й
-- пошуку — як і було, campaign.countersScope. Лише нові ключі. ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'campaign.att.scopeProject',       N'en', N'{period} · project {project}', 1),
    (N'campaign.att.scopeSearch',        N'en', N'{period} · all projects · documents matching “{search}”', 1),
    (N'campaign.att.scopeProjectSearch', N'en', N'{period} · project {project} · documents matching “{search}”', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'campaign.att.scopeProject',       N'ru', N'{period} · проект {project}'),
    (N'campaign.att.scopeProject',       N'kz', N'{period} · {project} жобасы'),
    (N'campaign.att.scopeSearch',        N'ru', N'{period} · все проекты · документы по запросу «{search}»'),
    (N'campaign.att.scopeSearch',        N'kz', N'{period} · барлық жобалар · «{search}» сұрауы бойынша құжаттар'),
    (N'campaign.att.scopeProjectSearch', N'ru', N'{period} · проект {project} · документы по запросу «{search}»'),
    (N'campaign.att.scopeProjectSearch', N'kz', N'{period} · {project} жобасы · «{search}» сұрауы бойынша құжаттар')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CAMPAIGN:scope-l9 ── кінець секції ──

-- CAMPAIGN:scope-l9 ── прибрані ключі: старий огляд кампанії по проєктах (BE-22) замінено екраном по документах (PR #1287);
-- обрізаного переліку проєктів, «хто затримує кампанію» і колонок таблиці проєктів більше немає, клієнт цих рядків не просить.
-- Видаляються лише рядки з незміненим текстом (переписані адміністратором лишаються) ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'campaign.truncatedTitle', N'en', N'Showing {shown} of {total} projects'),
    (N'campaign.truncatedTitle', N'ru', N'Показано проектов: {shown} из {total}'),
    (N'campaign.truncatedTitle', N'kz', N'{total} жобаның {shown} көрсетілген'),
    (N'campaign.truncatedListHint', N'en', N'Only the list is cut short. The totals above count all {total} projects of the period.'),
    (N'campaign.truncatedListHint', N'ru', N'Сокращён только список. Итоги выше учитывают все проекты периода ({total}).'),
    (N'campaign.truncatedListHint', N'kz', N'Тек тізім қысқартылған. Жоғарыдағы жиындар кезеңнің барлық {total} жобасын есептейді.'),
    (N'campaign.laggingTitle', N'en', N'Holding up the campaign'),
    (N'campaign.laggingTitle', N'ru', N'Задерживают кампанию'),
    (N'campaign.laggingTitle', N'kz', N'Науқанды кешіктіретіндер'),
    (N'campaign.nobodyLagging', N'en', N'Nobody is holding up the campaign'),
    (N'campaign.nobodyLagging', N'ru', N'Кампанию никто не задерживает'),
    (N'campaign.nobodyLagging', N'kz', N'Науқанды ешкім кешіктірмейді'),
    (N'campaign.nobodyLaggingServerHint', N'en', N'No project is past its submission deadline or close to it. Projects still in progress are counted in the totals.'),
    (N'campaign.nobodyLaggingServerHint', N'ru', N'Ни один проект не пропустил срок подачи и не приблизился к нему. Проекты в работе учтены в итогах.'),
    (N'campaign.nobodyLaggingServerHint', N'kz', N'Бірде-бір жоба тапсыру мерзімін өткізбеген және оған жақындамаған. Орындалып жатқан жобалар жиындарда ескерілген.'),
    (N'campaign.progress.InProgress', N'en', N'In progress'),
    (N'campaign.progress.InProgress', N'ru', N'В работе'),
    (N'campaign.progress.InProgress', N'kz', N'Орындалуда'),
    (N'campaign.progressColumn', N'en', N'Status'),
    (N'campaign.progressColumn', N'ru', N'Статус'),
    (N'campaign.progressColumn', N'kz', N'Күйі'),
    (N'campaign.projectCode', N'en', N'Project code'),
    (N'campaign.projectCode', N'ru', N'Код проекта'),
    (N'campaign.projectCode', N'kz', N'Жоба коды'),
    (N'campaign.projectName', N'en', N'Project'),
    (N'campaign.projectName', N'ru', N'Проект'),
    (N'campaign.projectName', N'kz', N'Жоба'),
    (N'campaign.documents', N'en', N'Documents'),
    (N'campaign.documents', N'ru', N'Документы'),
    (N'campaign.documents', N'kz', N'Құжаттар')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- CAMPAIGN:scope-l9 ── кінець секції ──
