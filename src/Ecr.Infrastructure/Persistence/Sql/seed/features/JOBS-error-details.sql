-- JOBS:error-details -- the whole reason of a failed job beside the short one, which counts what it had to leave out.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.errorDetails', N'en', N'Full reason with the whole list', 1),
    (N'jobs.errorDetailsWithheld', N'en', N'The reason above is shortened. The full list may name sheets you have no access to, so it is not shown. Ask someone who can see the whole document to open this job.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.errorDetails', N'ru', N'Полная причина со всем списком'),
    (N'jobs.errorDetails', N'kz', N'Толық тізімі бар толық себеп'),
    (N'jobs.errorDetailsWithheld', N'ru', N'Причина выше сокращена. В полном списке могут быть листы, к которым у вас нет доступа, поэтому он не показан. Попросите того, кто видит весь документ, открыть эту задачу.'),
    (N'jobs.errorDetailsWithheld', N'kz', N'Жоғарыдағы себеп қысқартылған. Толық тізімде сізге қолжетімсіз парақтар болуы мүмкін, сондықтан ол көрсетілмейді. Құжатты толық көретін адамнан осы тапсырманы ашуды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
