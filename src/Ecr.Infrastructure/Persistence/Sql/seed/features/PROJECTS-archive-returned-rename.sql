-- PROJECTS:archive-returned-rename ── ✎ рішення власника 16.12 (PR #1276): у готовності до архіву, листах і «Моїх завданнях»
-- «NotSubmitted» означало «повернуто на доопрацювання» — назви ключів і заповнювача {notSubmitted} перейменовано на returned.
-- Нові ключі несуть ПОТОЧНІ тексти (16.12); давні прибрано з каталогу й з наявних баз (#UiRemoved — і текст 16.12, і давніший,
-- на базах, куди 16.12 ще не дійшло). ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.archiveReadiness.blocker.Returned', N'en', N'Sheets returned for rework and not resubmitted: {count}.', 1),
    (N'projects.archiveReadiness.returned', N'en', N'Returned for rework', 1),
    (N'notifications.projectArchiveNotReady.statusReturned', N'en', N'returned for rework', 1),
    (N'notifications.projectArchiveNotReady.reason.returned', N'en', N'some sheets returned for rework are not resubmitted', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.archiveReadiness.blocker.Returned', N'ru', N'Возвращённые на доработку листы не поданы повторно: {count}.'),
    (N'projects.archiveReadiness.blocker.Returned', N'kz', N'Пысықтауға қайтарылған парақтар қайта тапсырылмаған: {count}.'),
    (N'projects.archiveReadiness.returned', N'ru', N'Возвращены на доработку'),
    (N'projects.archiveReadiness.returned', N'kz', N'Пысықтауға қайтарылған'),
    (N'notifications.projectArchiveNotReady.statusReturned', N'ru', N'возвращён на доработку'),
    (N'notifications.projectArchiveNotReady.statusReturned', N'kz', N'пысықтауға қайтарылған'),
    (N'notifications.projectArchiveNotReady.reason.returned', N'ru', N'есть возвращённые на доработку листы, не поданные повторно'),
    (N'notifications.projectArchiveNotReady.reason.returned', N'kz', N'пысықтауға қайтарылып, қайта ұсынылмаған парақтар бар')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- «Мої завдання»: заповнювач {notSubmitted} → {returned}. Ключ той самий; оновлюються і текст 16.12, і давніший (16.12 змінило
-- значення в каталозі без рядка оновлення — на наявних базах міг лишитися «Not submitted: …»).
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'myTasks.projectTasks.archiveCounts', N'en',
     N'Returned for rework: {notSubmitted} · Submitted, not approved: {submitted}',
     N'Returned for rework: {returned} · Submitted, not approved: {submitted}'),
    (N'myTasks.projectTasks.archiveCounts', N'en',
     N'Not submitted: {notSubmitted} · Submitted, not approved: {submitted}',
     N'Returned for rework: {returned} · Submitted, not approved: {submitted}'),
    (N'myTasks.projectTasks.archiveCounts', N'ru',
     N'Возвращено на доработку: {notSubmitted} · Подано, не согласовано: {submitted}',
     N'Возвращено на доработку: {returned} · Подано, не согласовано: {submitted}'),
    (N'myTasks.projectTasks.archiveCounts', N'ru',
     N'Не подано: {notSubmitted} · Подано, не согласовано: {submitted}',
     N'Возвращено на доработку: {returned} · Подано, не согласовано: {submitted}'),
    (N'myTasks.projectTasks.archiveCounts', N'kz',
     N'Пысықтауға қайтарылған: {notSubmitted} · Тапсырылған, келісілмеген: {submitted}',
     N'Пысықтауға қайтарылған: {returned} · Тапсырылған, келісілмеген: {submitted}'),
    (N'myTasks.projectTasks.archiveCounts', N'kz',
     N'Тапсырылмаған: {notSubmitted} · Тапсырылған, келісілмеген: {submitted}',
     N'Пысықтауға қайтарылған: {returned} · Тапсырылған, келісілмеген: {submitted}')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- Давні ключі: прибрати з наявних баз (лише поки в базі не змінене адміністратором значення — умова епілогу).
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'projects.archiveReadiness.blocker.NotSubmitted', N'en', N'Sheets returned for rework and not resubmitted: {count}.'),
    (N'projects.archiveReadiness.blocker.NotSubmitted', N'ru', N'Возвращённые на доработку листы не поданы повторно: {count}.'),
    (N'projects.archiveReadiness.blocker.NotSubmitted', N'kz', N'Пысықтауға қайтарылған парақтар қайта тапсырылмаған: {count}.'),
    (N'projects.archiveReadiness.blocker.NotSubmitted', N'en', N'Expected sheets not submitted: {count}.'),
    (N'projects.archiveReadiness.blocker.NotSubmitted', N'ru', N'Не поданы ожидаемые листы: {count}.'),
    (N'projects.archiveReadiness.blocker.NotSubmitted', N'kz', N'Күтілетін парақтар тапсырылмаған: {count}.'),
    (N'projects.archiveReadiness.notSubmitted', N'en', N'Returned for rework'),
    (N'projects.archiveReadiness.notSubmitted', N'ru', N'Возвращены на доработку'),
    (N'projects.archiveReadiness.notSubmitted', N'kz', N'Пысықтауға қайтарылған'),
    (N'projects.archiveReadiness.notSubmitted', N'en', N'Not submitted'),
    (N'projects.archiveReadiness.notSubmitted', N'ru', N'Не поданы'),
    (N'projects.archiveReadiness.notSubmitted', N'kz', N'Тапсырылмаған'),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted', N'en', N'returned for rework'),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted', N'ru', N'возвращён на доработку'),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted', N'kz', N'пысықтауға қайтарылған'),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted', N'en', N'not submitted'),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted', N'ru', N'не подан'),
    (N'notifications.projectArchiveNotReady.statusNotSubmitted', N'kz', N'ұсынылмаған'),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted', N'en', N'some sheets returned for rework are not resubmitted'),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted', N'ru', N'есть возвращённые на доработку листы, не поданные повторно'),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted', N'kz', N'пысықтауға қайтарылып, қайта ұсынылмаған парақтар бар'),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted', N'en', N'some expected sheets are not submitted'),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted', N'ru', N'есть неподанные ожидаемые листы'),
    (N'notifications.projectArchiveNotReady.reason.notSubmitted', N'kz', N'ұсынылмаған күтілетін парақтар бар')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-returned-rename ── кінець секції ──
