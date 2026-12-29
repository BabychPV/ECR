-- PROJECTS:archive-readiness-grouped ── ✎ fx-lifecycle-not-submitted-grouped (тестер b75 MED-3): «Not submitted» за документом ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.archiveReadiness.docCount',          N'en', N'{count} sheet-period(s) returned for rework', 1),
    (N'projects.archiveReadiness.findDocument',      N'en', N'Find document', 1),
    (N'projects.archiveReadiness.noMatch',           N'en', N'No document matches.', 1),
    (N'projects.archiveReadiness.month',             N'en', N'Period', 1),
    (N'projects.archiveReadiness.docRejected',       N'en', N'returned: {count}', 1),
    (N'projects.archiveReadiness.sheetsFailed',      N'en', N'The sheets of this document could not be loaded.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.archiveReadiness.docCount',          N'ru', N'Возвращено на доработку листов×периодов: {count}'),
    (N'projects.archiveReadiness.docCount',          N'kz', N'Пысықтауға қайтарылған парақ×кезең: {count}'),
    (N'projects.archiveReadiness.findDocument',      N'ru', N'Найти документ'),
    (N'projects.archiveReadiness.findDocument',      N'kz', N'Құжатты табу'),
    (N'projects.archiveReadiness.noMatch',           N'ru', N'Документов не найдено.'),
    (N'projects.archiveReadiness.noMatch',           N'kz', N'Құжат табылмады.'),
    (N'projects.archiveReadiness.month',             N'ru', N'Период'),
    (N'projects.archiveReadiness.month',             N'kz', N'Кезең'),
    (N'projects.archiveReadiness.docRejected',       N'ru', N'возвращено: {count}'),
    (N'projects.archiveReadiness.docRejected',       N'kz', N'қайтарылды: {count}'),
    (N'projects.archiveReadiness.sheetsFailed',      N'ru', N'Не удалось загрузить листы этого документа.'),
    (N'projects.archiveReadiness.sheetsFailed',      N'kz', N'Бұл құжаттың парақтарын жүктеу мүмкін болмады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-readiness-grouped ── кінець секції ──
