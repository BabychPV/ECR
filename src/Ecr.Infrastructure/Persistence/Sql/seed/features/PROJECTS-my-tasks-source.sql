-- PROJECTS:my-tasks-source ── ✎ project-window (§7.7): «Мої завдання» — торішній проєкт-джерело потоку без наступника (запис джерела на новий рік не створився) ──
-- ⚠ kz — робочий переклад, на звірку термінологу. {year} — новий рік; {project} — код торішнього проєкту-джерела; {count} — число; {stream} — код потоку.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'myTasks.projectTasks.noSuccessor', N'en', N'Assign a document source project for {year}: the source project has no next-year project', 1),
    (N'myTasks.projectTasks.noSuccessorStreams', N'en', N'Streams read documents of {project}, which has no project for the new year: {count}', 1),
    (N'myTasks.projectTasks.noSuccessorStream', N'en', N'Stream {stream} reads documents of {project}, which has no project for the new year', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'myTasks.projectTasks.noSuccessor', N'ru', N'Назначить проект-источник документов на {year} год: у проекта-источника нет проекта следующего года'),
    (N'myTasks.projectTasks.noSuccessor', N'kz', N'{year} жылға құжаттардың дереккөз жобасын тағайындау: дереккөз жобасының келесі жылғы жобасы жоқ'),
    (N'myTasks.projectTasks.noSuccessorStreams', N'ru', N'Потоки читают документы {project}, у которого нет проекта на новый год: {count}'),
    (N'myTasks.projectTasks.noSuccessorStreams', N'kz', N'Ағындар {project} құжаттарын оқиды, оның жаңа жылға жобасы жоқ: {count}'),
    (N'myTasks.projectTasks.noSuccessorStream', N'ru', N'Поток {stream} читает документы {project}, у которого нет проекта на новый год'),
    (N'myTasks.projectTasks.noSuccessorStream', N'kz', N'{stream} ағыны {project} құжаттарын оқиды, оның жаңа жылға жобасы жоқ')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:my-tasks-source ── кінець секції ──
