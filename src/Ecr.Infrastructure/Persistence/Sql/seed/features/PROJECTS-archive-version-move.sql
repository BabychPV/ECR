-- PROJECTS:archive-version-move -- F325: a project is not archived while its move to another version of a template has not ended --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRD-0409.archiveVersionMove', N'en', N'Project {projectCode} was not archived: its move to another version of the template has not finished. Wait until the move is done. If it has stopped, start the same move again. Then archive the project.', 1),
    (N'jobs.autoArchiveVersionMove', N'en', N'Not archived, because the move to another version of the template has not finished ({count}): {projects}. The next run tries again. If a move has stopped, start the same move again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRD-0409.archiveVersionMove', N'ru', N'Проект {projectCode} не перенесён в архив: его перенос на другую версию шаблона не завершён. Дождитесь окончания переноса. Если он остановился, запустите тот же перенос ещё раз. Затем архивируйте проект.'),
    (N'err.ECR-PRD-0409.archiveVersionMove', N'kz', N'{projectCode} жобасы мұрағатталмады: оны үлгінің басқа нұсқасына көшіру аяқталған жоқ. Көшірудің аяқталуын күтіңіз. Ол тоқтап қалса, сол көшіруді қайта іске қосыңыз. Содан кейін жобаны мұрағаттаңыз.'),
    (N'jobs.autoArchiveVersionMove', N'ru', N'Не перенесены в архив, потому что перенос на другую версию шаблона не завершён ({count}): {projects}. Следующий запуск повторит попытку. Если перенос остановился, запустите тот же перенос ещё раз.'),
    (N'jobs.autoArchiveVersionMove', N'kz', N'Үлгінің басқа нұсқасына көшіру аяқталмағандықтан мұрағатталмады ({count}): {projects}. Келесі іске қосу әрекетті қайталайды. Көшіру тоқтап қалса, сол көшіруді қайта іске қосыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-version-move -- end --
