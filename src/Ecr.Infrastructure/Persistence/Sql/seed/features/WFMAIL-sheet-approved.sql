-- WFMAIL:sheet-approved ── ru/kz: лист «Аркуш затверджено» супервізору (b50, вимога людини 05.12; `SheetWorkflowNotifier.ApprovedAsync`, `NotificationEventKind.SheetApproved`) ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.event.SheetApproved', N'ru', N'Лист утверждён'),
    (N'notifications.event.SheetApproved', N'kz', N'Парақ бекітілді'),
    (N'notifications.sheetApproved.subject', N'ru', N'ECR: {document}, лист {sheet}, период {period} утверждён'),
    (N'notifications.sheetApproved.subject', N'kz', N'ECR: {document}, {sheet} парағы, {period} кезеңі бекітілді'),
    (N'notifications.sheetApproved.body', N'ru', N'{by} утвердил(а) лист {sheet} документа {document} за период {period} ({at}). Открыть лист: {link}'),
    (N'notifications.sheetApproved.body', N'kz', N'{by} {document} құжатының {sheet} парағын {period} кезеңі үшін бекітті ({at}). Парақты ашу: {link}'),
    (N'notificationTemplates.recipientsSheetApproved', N'ru', N'Получают супервизоры документов проекта (роль «Супервизор документов»), если видят лист. Утвердивший лист письма не получает.'),
    (N'notificationTemplates.recipientsSheetApproved', N'kz', N'Жоба құжаттарының супервайзерлері («Құжаттар супервайзері» рөлі), егер парақты көрсе, алады. Парақты бекіткен адам хат алмайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- WFMAIL:sheet-approved ── кінець секції ──
-- WFMAIL:sheet-approved ── en: лист «Аркуш затверджено» (`SheetWorkflowNotifier`); підстановки {document} {sheet} {period} {by} {at} {link}; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.event.SheetApproved', N'en', N'Sheet approved', 1),
    (N'notifications.sheetApproved.subject', N'en', N'ECR: {document}, sheet {sheet}, period {period} approved', 1),
    (N'notifications.sheetApproved.body', N'en', N'{by} approved sheet {sheet} of document {document} for period {period} on {at}. Open the sheet: {link}', 1),
    (N'notificationTemplates.recipientsSheetApproved', N'en', N'Sent to the project''s document supervisors (role "Document supervisor") if they can see the sheet. The person who approved it gets nothing.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- WFMAIL:sheet-approved ── кінець секції ──
-- WFMAIL:sheet-approved ── «подано» тепер шле й власнику документа та чинному заступнику: змінений опис адресатів (P44C:sheet-mail) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'notificationTemplates.recipientsSheetSubmitted', N'en',
     N'Sent to the people who can approve the sheet at its current route step and can see it. The person who submitted it gets nothing.',
     N'Sent to the people who can approve the sheet at its current route step, to the document owner and to the owner''s current deputy, if they can see the sheet. The person who submitted it gets nothing.'),
    (N'notificationTemplates.recipientsSheetSubmitted', N'ru',
     N'Получают те, кто может согласовать лист на текущем шаге маршрута и видит его. Подавший лист письма не получает.',
     N'Получают те, кто может согласовать лист на текущем шаге маршрута, владелец документа и его действующий заместитель, если видят лист. Подавший лист письма не получает.'),
    (N'notificationTemplates.recipientsSheetSubmitted', N'kz',
     N'Парақты маршруттың ағымдағы қадамында келісе алатын және оны көретіндер алады. Парақты жіберген адам хат алмайды.',
     N'Парақты маршруттың ағымдағы қадамында келісе алатындар, құжат иесі және оның қолданыстағы орынбасары, егер парақты көрсе, алады. Парақты жіберген адам хат алмайды.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- WFMAIL:sheet-approved ── кінець секції ──
