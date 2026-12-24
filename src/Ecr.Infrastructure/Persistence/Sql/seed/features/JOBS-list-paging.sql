-- JOBS:list-paging -- the job list comes in pages: how many of the loaded jobs match, and the refusal of a negative offset (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.foundInLoaded', N'ru', N'Подходят {found} из загруженных задач ({count})'),
    (N'jobs.foundInLoaded', N'kz', N'Жүктелген {count} тапсырманың {found} сәйкес келеді'),
    (N'err.ECR-REQ-0422.jobOffset', N'ru', N'Начало страницы списка задач не может быть отрицательным: {offset}.'),
    (N'err.ECR-REQ-0422.jobOffset', N'kz', N'Тапсырмалар тізімі бетінің басы теріс сан бола алмайды: {offset}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.foundInLoaded', N'en', N'{found} of the {count} loaded jobs match', 1),
    (N'err.ECR-REQ-0422.jobOffset', N'en', N'The start of a job list page cannot be negative: {offset}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- JOBS:list-paging -- end --
