-- HEALTH:consistency-overdue -- check `consistency` on /health/ready (`ConsistencyCheckHealthCheck`) and the state of a rule that a
-- trusted foreign key guarantees (`ChecksPerformed.tsx`). kz: working translation, for the terminologist to verify.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'consistency.checks.guaranteed', N'en', N'Guaranteed by a database key, not read', 1),
    (N'health.check.consistency',      N'en', N'Data consistency check', 1),
    (N'health.consistency.ok',         N'en', N'The data consistency check runs on schedule.', 1),
    (N'health.consistency.overdue',    N'en', N'The data consistency check has not finished since {since} ({sinceLocal} server time). It starts by itself only at night: check that the service runs between {from} and {to} server time (Jobs, Schedules tab) and the job log (consistency-check). It can be started by hand at any time on the "Consistency issues" screen.', 1),
    (N'health.consistency.unknown',    N'en', N'It is not known when the data consistency check last ran: the database did not answer. See the card "Database" and the service log.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'consistency.checks.guaranteed', N'ru', N'Гарантировано ключом базы данных, не читалось'),
    (N'consistency.checks.guaranteed', N'kz', N'Дерекқор кілтімен кепілдендірілген, оқылмады'),
    (N'health.check.consistency',      N'ru', N'Проверка согласованности данных'),
    (N'health.check.consistency',      N'kz', N'Деректердің келісімділігін тексеру'),
    (N'health.consistency.ok',         N'ru', N'Проверка согласованности данных выполняется по расписанию.'),
    (N'health.consistency.ok',         N'kz', N'Деректердің келісімділігін тексеру кесте бойынша орындалады.'),
    (N'health.consistency.overdue',    N'ru', N'Проверка согласованности данных не завершалась с {since} ({sinceLocal} по времени сервера). Сама она запускается только ночью: проверьте, что служба работает с {from} до {to} по времени сервера (Задачи, вкладка «Расписание»), и журнал задач (consistency-check). Вручную её можно запустить в любое время на экране «Замечания согласованности».'),
    (N'health.consistency.overdue',    N'kz', N'Деректердің келісімділігін тексеру {since} бастап (сервер уақыты бойынша {sinceLocal}) аяқталмаған. Ол өздігінен тек түнде іске қосылады: қызметтің сервер уақыты бойынша {from}–{to} аралығында жұмыс істейтінін (Тапсырмалар, «Кесте» қойындысы) және тапсырмалар журналын (consistency-check) тексеріңіз. Оны «Сәйкестік ескертпелері» экранында кез келген уақытта қолмен іске қосуға болады.'),
    (N'health.consistency.unknown',    N'ru', N'Неизвестно, когда последний раз выполнялась проверка согласованности данных: база данных не ответила. См. карточку «База данных» и журнал службы.'),
    (N'health.consistency.unknown',    N'kz', N'Деректердің келісімділігін тексеру соңғы рет қашан орындалғаны белгісіз: дерекқор жауап бермеді. «Дерекқор» картасын және қызмет журналын қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
