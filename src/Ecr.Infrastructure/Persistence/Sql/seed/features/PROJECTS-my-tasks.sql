-- PROJECTS:my-tasks ── ✎ project-window (етап 6, §9 п.5): «Мої завдання» — блок «Завдання проєктів» (активувати чернетку наступного року, аркуші для архівації, джерело на рік) ──
-- ⚠ kz — робочий переклад, на звірку термінологу. {year} — рік проєкту; {notSubmitted}/{submitted}/{count} — числа; {stream} — код потоку.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'myTasks.projectTasks.title', N'en', N'Project tasks', 1),
    (N'myTasks.projectTasks.error', N'en', N'Could not load your project tasks.', 1),
    (N'myTasks.projectTasks.more', N'en', N'Show more', 1),
    (N'myTasks.projectTasks.activate', N'en', N'Activate the {year} project', 1),
    (N'myTasks.projectTasks.activateHint', N'en', N'The next-year draft is waiting for activation. Until then the data of {year} has no active project.', 1),
    (N'myTasks.projectTasks.openLifecycle', N'en', N'Open lifecycle', 1),
    (N'myTasks.projectTasks.archive', N'en', N'Resubmit or approve sheets to archive {year}', 1),
    (N'myTasks.projectTasks.archiveCounts', N'en', N'Returned for rework: {notSubmitted} · Submitted, not approved: {submitted}', 1),
    (N'myTasks.projectTasks.openReadiness', N'en', N'Open archive readiness', 1),
    (N'myTasks.projectTasks.source', N'en', N'Assign a document source project for {year}', 1),
    (N'myTasks.projectTasks.sourceStreams', N'en', N'Streams without a source project: {count}', 1),
    (N'myTasks.projectTasks.sourceStream', N'en', N'Stream {stream} has no source project for this year', 1),
    (N'myTasks.projectTasks.openStreams', N'en', N'Open streams', 1),
    (N'err.ECR-REQ-0422.projectTasksCursorInvalid', N'en', N'The page cursor of project tasks is not valid. Reload the list.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'myTasks.projectTasks.title', N'ru', N'Задачи проектов'),
    (N'myTasks.projectTasks.title', N'kz', N'Жоба тапсырмалары'),
    (N'myTasks.projectTasks.error', N'ru', N'Не удалось загрузить задачи проектов.'),
    (N'myTasks.projectTasks.error', N'kz', N'Жоба тапсырмаларын жүктеу мүмкін болмады.'),
    (N'myTasks.projectTasks.more', N'ru', N'Показать ещё'),
    (N'myTasks.projectTasks.more', N'kz', N'Көбірек көрсету'),
    (N'myTasks.projectTasks.activate', N'ru', N'Активировать проект {year} года'),
    (N'myTasks.projectTasks.activate', N'kz', N'{year} жылғы жобаны белсендіру'),
    (N'myTasks.projectTasks.activateHint', N'ru', N'Черновик проекта следующего года ждёт активации. До неё у данных {year} года нет активного проекта.'),
    (N'myTasks.projectTasks.activateHint', N'kz', N'Келесі жылғы жобаның жобасы белсендіруді күтуде. Оған дейін {year} жылғы деректердің белсенді жобасы жоқ.'),
    (N'myTasks.projectTasks.openLifecycle', N'ru', N'Открыть жизненный цикл'),
    (N'myTasks.projectTasks.openLifecycle', N'kz', N'Өмірлік циклді ашу'),
    (N'myTasks.projectTasks.archive', N'ru', N'Повторно подать или согласовать листы для архивации {year} года'),
    (N'myTasks.projectTasks.archive', N'kz', N'{year} жылды мұрағаттау үшін парақтарды қайта тапсыру немесе келісу'),
    (N'myTasks.projectTasks.archiveCounts', N'ru', N'Возвращено на доработку: {notSubmitted} · Подано, не согласовано: {submitted}'),
    (N'myTasks.projectTasks.archiveCounts', N'kz', N'Пысықтауға қайтарылған: {notSubmitted} · Тапсырылған, келісілмеген: {submitted}'),
    (N'myTasks.projectTasks.openReadiness', N'ru', N'Открыть готовность к архивации'),
    (N'myTasks.projectTasks.openReadiness', N'kz', N'Мұрағаттауға дайындықты ашу'),
    (N'myTasks.projectTasks.source', N'ru', N'Назначить проект-источник документов на {year} год'),
    (N'myTasks.projectTasks.source', N'kz', N'{year} жылға құжаттардың дереккөз жобасын тағайындау'),
    (N'myTasks.projectTasks.sourceStreams', N'ru', N'Потоков без проекта-источника: {count}'),
    (N'myTasks.projectTasks.sourceStreams', N'kz', N'Дереккөз жобасы жоқ ағындар: {count}'),
    (N'myTasks.projectTasks.sourceStream', N'ru', N'У потока {stream} нет проекта-источника на этот год'),
    (N'myTasks.projectTasks.sourceStream', N'kz', N'{stream} ағынында осы жылға дереккөз жобасы жоқ'),
    (N'myTasks.projectTasks.openStreams', N'ru', N'Открыть потоки'),
    (N'myTasks.projectTasks.openStreams', N'kz', N'Ағындарды ашу'),
    (N'err.ECR-REQ-0422.projectTasksCursorInvalid', N'ru', N'Курсор страницы задач проектов недействителен. Обновите список.'),
    (N'err.ECR-REQ-0422.projectTasksCursorInvalid', N'kz', N'Жоба тапсырмалары бетінің курсоры жарамсыз. Тізімді жаңартыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:my-tasks ── кінець секції ──
