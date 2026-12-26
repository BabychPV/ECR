-- JOBS:error-details -- the whole reason of a failed job beside the short one, which counts what it had to leave out.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.errorDetails', N'en', N'Full reason with the whole list', 1),
    (N'jobs.errorDetailsWithheld', N'en', N'The reason above is shortened. The full one may name data you have no access to, so it is not shown. Ask an administrator or someone who sees all of it to open this job.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.errorDetails', N'ru', N'Полная причина со всем списком'),
    (N'jobs.errorDetails', N'kz', N'Толық тізімі бар толық себеп'),
    (N'jobs.errorDetailsWithheld', N'ru', N'Причина выше сокращена. В полной могут быть названы данные, к которым у вас нет доступа, поэтому она не показана. Попросите администратора или того, кто видит их все, открыть эту задачу.'),
    (N'jobs.errorDetailsWithheld', N'kz', N'Жоғарыдағы себеп қысқартылған. Толық себепте сізге қолжетімсіз деректер аталуы мүмкін, сондықтан ол көрсетілмейді. Әкімшіден немесе олардың бәрін көретін адамнан осы тапсырманы ашуды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
