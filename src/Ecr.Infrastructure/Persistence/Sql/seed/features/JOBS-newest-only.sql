-- JOBS:newest-only -- the job list says when a search looks only through the newest jobs (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.newestOnly', N'ru', N'Поиск идёт только по {count} {count|самой новой задаче, подходящей|самым новым задачам, подходящим|самым новым задачам, подходящим} под остальные фильтры: более старой задачи здесь может не быть.'),
    (N'jobs.newestOnly', N'kz', N'Іздеу тек басқа сүзгілерге сәйкес келетін ең жаңа {count} тапсырма арасында жүреді: ескірек тапсырма мұнда болмауы мүмкін.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.newestOnly', N'en', N'Only the newest {count} {count|job|jobs} that {count|matches|match} the other filters {count|is|are} searched: an older one may be missing here.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS:newest-only -- end --
