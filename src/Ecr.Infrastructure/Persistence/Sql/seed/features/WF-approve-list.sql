-- WF:approve-list -- F108: the approval window says what it reads, and what to do without the right to see the list of changes.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.changesSinceSubmission.reading', N'en', N'Reading what changed since the submission. You can approve when the list is here; you can also close this window, nothing is approved yet.', 1),
    (N'workflow.changesSinceSubmission.noRight', N'en', N'The list of changes since the submission is not open to you, or the sheet is no longer there, so it cannot be approved here. Reload the page. If the sheet is still there, ask the project administrator for the right to view it, then open this window again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.changesSinceSubmission.reading', N'ru', N'Читаем, что изменилось после подачи. Утвердить можно, когда список появится; окно можно и закрыть, пока ничего не утверждено.'),
    (N'workflow.changesSinceSubmission.reading', N'kz', N'Тапсырғаннан кейін не өзгергені оқылуда. Тізім шыққанда бекітуге болады; терезені жабуға да болады, әзірге ештеңе бекітілген жоқ.'),
    (N'workflow.changesSinceSubmission.noRight', N'ru', N'Список изменений после подачи вам недоступен или листа уже нет, поэтому утвердить его здесь нельзя. Обновите страницу. Если лист на месте, попросите у администратора проекта право на его просмотр и откройте это окно снова.'),
    (N'workflow.changesSinceSubmission.noRight', N'kz', N'Тапсырғаннан кейінгі өзгерістер тізімі сізге қолжетімсіз немесе парақ енді жоқ, сондықтан оны осы жерде бекіту мүмкін емес. Бетті жаңартыңыз. Парақ орнында болса, жоба әкімшісінен оны көру құқығын сұраңыз да, осы терезені қайта ашыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
