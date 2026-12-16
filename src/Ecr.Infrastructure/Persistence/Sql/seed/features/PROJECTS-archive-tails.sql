-- PROJECTS:archive-tails ── ✎ project-window (етап 7, порція 2, хвости): попередній перегляд нічного перенесення в «Archive settings…» ──
-- ⚠ kz — робочий переклад, на звірку термінологу. {projects} — коди проєктів року через кому.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.archiveTransferPreview.title', N'en', N'What moves to the archive tonight', 1),
    (N'projects.archiveTransferPreview.loading', N'en', N'Checking which years are ready…', 1),
    (N'projects.archiveTransferPreview.empty', N'en', N'Nothing: no year is ready to be moved yet.', 1),
    (N'projects.archiveTransferPreview.off', N'en', N'The transfer is switched off. These years would move on the first night after it is switched on.', 1),
    (N'projects.archiveTransferPreview.year', N'en', N'Year {year}: {projects}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.archiveTransferPreview.title', N'ru', N'Что будет перенесено в архив ближайшей ночью'),
    (N'projects.archiveTransferPreview.title', N'kz', N'Ең жақын түнде мұрағатқа не көшіріледі'),
    (N'projects.archiveTransferPreview.loading', N'ru', N'Проверяем, какие годы готовы…'),
    (N'projects.archiveTransferPreview.loading', N'kz', N'Қай жылдар дайын екені тексерілуде…'),
    (N'projects.archiveTransferPreview.empty', N'ru', N'Ничего: ни один год ещё не готов к переносу.'),
    (N'projects.archiveTransferPreview.empty', N'kz', N'Ештеңе: әзірге бірде-бір жыл көшіруге дайын емес.'),
    (N'projects.archiveTransferPreview.off', N'ru', N'Перенос выключен. Эти годы будут перенесены в первую ночь после его включения.'),
    (N'projects.archiveTransferPreview.off', N'kz', N'Тасымалдау өшірулі. Бұл жылдар ол қосылғаннан кейінгі алғашқы түнде көшіріледі.'),
    (N'projects.archiveTransferPreview.year', N'ru', N'{year} год: {projects}'),
    (N'projects.archiveTransferPreview.year', N'kz', N'{year} жыл: {projects}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-tails ── кінець секції ──
