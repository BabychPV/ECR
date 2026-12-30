-- F372: a job during which the service ended five times. kz - a working translation, for the terminologist to check.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.processEndsTooOften', N'ru', N'Служба завершалась {count} раз во время выполнения этой задачи, поэтому сама она больше не запускается. Задача сохранена. Выясните по журналу службы, почему служба завершалась, затем запустите задачу снова на этой странице.'),
    (N'jobs.processEndsTooOften', N'kz', N'Осы тапсырма орындалып жатқанда қызмет {count} рет тоқтады, сондықтан ол енді өзі іске қосылмайды. Тапсырма сақталған. Қызметтің неге тоқтағанын қызмет журналынан анықтап, тапсырманы осы бетте қайта іске қосыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.processEndsTooOften', N'en', N'The service ended {count} times while this job was running, so the job no longer starts by itself. It is kept. Find out from the log of the service why it ended, then start the job again on this page.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
