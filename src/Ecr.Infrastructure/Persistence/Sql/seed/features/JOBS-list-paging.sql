-- JOBS:list-paging -- the job list comes in pages: how many of the loaded jobs match, and the refusal of a negative offset (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.foundInLoaded', N'ru', N'Подходят {found} из загруженных задач ({count})'),
    (N'jobs.foundInLoaded', N'kz', N'Жүктелген {count} тапсырманың {found} сәйкес келеді'),
    (N'err.ECR-REQ-0422.jobCursor', N'ru', N'Не удалось определить, с какого места продолжать список задач. Обновите страницу.'),
    (N'err.ECR-REQ-0422.jobCursor', N'kz', N'Тапсырмалар тізімін қай жерден жалғастыру керегі анықталмады. Бетті жаңартыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.foundInLoaded', N'en', N'{found} of the {count} loaded {count|job|jobs} {found|matches|match}', 1),
    (N'err.ECR-REQ-0422.jobCursor', N'en', N'Could not tell where to continue the job list from. Reload the page.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS:list-paging -- end --
