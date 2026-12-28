-- PERMITS:my-tasks: "Permits to renew" in "My tasks" (F295): ended permits, a partial list, a failure; ru/kz
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'myTasks.permits.ended.one', N'ru', N'Срок истёк {count} день назад'),
    (N'myTasks.permits.ended.few', N'ru', N'Срок истёк {count} дня назад'),
    (N'myTasks.permits.ended.many', N'ru', N'Срок истёк {count} дней назад'),
    (N'myTasks.permits.ended.other', N'ru', N'Срок истёк {count} дн. назад'),
    (N'myTasks.permits.ended.one', N'kz', N'Мерзімі {count} күн бұрын бітті'),
    (N'myTasks.permits.ended.few', N'kz', N'Мерзімі {count} күн бұрын бітті'),
    (N'myTasks.permits.ended.many', N'kz', N'Мерзімі {count} күн бұрын бітті'),
    (N'myTasks.permits.ended.other', N'kz', N'Мерзімі {count} күн бұрын бітті'),
    (N'myTasks.permits.endsIn.one', N'ru', N'Заканчивается через {count} день'),
    (N'myTasks.permits.endsIn.few', N'ru', N'Заканчивается через {count} дня'),
    (N'myTasks.permits.endsIn.many', N'ru', N'Заканчивается через {count} дней'),
    (N'myTasks.permits.endsIn.other', N'ru', N'Заканчивается через {count} дн.'),
    (N'myTasks.permits.endsIn.one', N'kz', N'{count} күннен кейін аяқталады'),
    (N'myTasks.permits.endsIn.few', N'kz', N'{count} күннен кейін аяқталады'),
    (N'myTasks.permits.endsIn.many', N'kz', N'{count} күннен кейін аяқталады'),
    (N'myTasks.permits.endsIn.other', N'kz', N'{count} күннен кейін аяқталады'),
    (N'myTasks.permits.endedToday', N'ru', N'Не действует с сегодняшнего дня'),
    (N'myTasks.permits.endedToday', N'kz', N'Бүгіннен бастап күшінде емес'),
    (N'myTasks.permits.part', N'ru', N'Показаны первые {count}, самые срочные сверху. Есть и другие.'),
    (N'myTasks.permits.part', N'kz', N'Алғашқы {count} көрсетілген, ең шұғылдары жоғарыда. Басқалары да бар.'),
    (N'myTasks.permits.error', N'ru', N'Не удалось загрузить разрешения к продлению.'),
    (N'myTasks.permits.error', N'kz', N'Ұзартуды қажет ететін рұқсаттарды жүктеу мүмкін болмады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PERMITS:my-tasks: en
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'myTasks.permits.ended.one', N'en', N'Ended {count} day ago', 1),
    (N'myTasks.permits.ended.few', N'en', N'Ended {count} days ago', 1),
    (N'myTasks.permits.ended.many', N'en', N'Ended {count} days ago', 1),
    (N'myTasks.permits.ended.other', N'en', N'Ended {count} days ago', 1),
    (N'myTasks.permits.endsIn.one', N'en', N'Ends in {count} day', 1),
    (N'myTasks.permits.endsIn.few', N'en', N'Ends in {count} days', 1),
    (N'myTasks.permits.endsIn.many', N'en', N'Ends in {count} days', 1),
    (N'myTasks.permits.endsIn.other', N'en', N'Ends in {count} days', 1),
    (N'myTasks.permits.endedToday', N'en', N'Not in force from today', 1),
    (N'myTasks.permits.part', N'en', N'The first {count} are shown, the most urgent on top. There are more.', 1),
    (N'myTasks.permits.error', N'en', N'Could not load the permits to renew.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS:my-tasks: changed texts; the new value is in LUX-my-tasks.sql
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'myTasks.permits.title', N'en', N'Permits ending soon', N'Permits to renew'),
    (N'myTasks.permits.title', N'ru', N'Разрешения скоро заканчиваются', N'Разрешения к продлению'),
    (N'myTasks.permits.title', N'kz', N'Мерзімі жақында бітетін рұқсаттар', N'Ұзартуды қажет ететін рұқсаттар')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
