-- HEALTH:approved-content -- check `approvedcontent` on /health/ready: approved sheets that hold no result bindings
-- (`ApprovedContentHealthCheck`, R4).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.approvedcontent',   N'en', N'Bindings of approved sheets', 1),
    (N'health.approvedcontent.ok',      N'en', N'Every approved sheet keeps the result bindings it was approved with.', 1),
    (N'health.approvedcontent.unknown', N'en', N'It could not be checked whether every approved sheet has its result bindings: the database did not answer.', 1),
    (N'health.approvedcontent.missing', N'en', N'Approved sheets without stored result bindings: {count}. If a binding is changed, their results change too. Run tools/approved-content/Freeze-ApprovedBindings.sql: first with Mode=DryRun for the list, then with Mode=Apply.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.check.approvedcontent',   N'ru', N'Привязки утверждённых листов'),
    (N'health.check.approvedcontent',   N'kz', N'Бекітілген парақтардың байламдары'),
    (N'health.approvedcontent.ok',      N'ru', N'Каждый утверждённый лист хранит привязки результатов, с которыми его утвердили.'),
    (N'health.approvedcontent.ok',      N'kz', N'Әр бекітілген парақ өзі бекітілген кездегі нәтиже байламдарын сақтайды.'),
    (N'health.approvedcontent.unknown', N'ru', N'Не удалось проверить, у всех ли утверждённых листов есть привязки результатов: база данных не ответила.'),
    (N'health.approvedcontent.unknown', N'kz', N'Барлық бекітілген парақта нәтиже байламдары бар-жоғын тексеру мүмкін болмады: дерекқор жауап бермеді.'),
    (N'health.approvedcontent.missing', N'ru', N'Утверждённые листы без сохранённых привязок результатов: {count}. Если изменить привязку, изменятся и их результаты. Запустите tools/approved-content/Freeze-ApprovedBindings.sql: сначала с Mode=DryRun, чтобы получить список, затем с Mode=Apply.'),
    (N'health.approvedcontent.missing', N'kz', N'Нәтиже байламдары сақталмаған бекітілген парақтар: {count}. Байлам өзгертілсе, олардың нәтижелері де өзгереді. tools/approved-content/Freeze-ApprovedBindings.sql іске қосыңыз: алдымен тізім алу үшін Mode=DryRun, содан кейін Mode=Apply.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
