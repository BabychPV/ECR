-- JOBS:migrate-mappings: the result of a move says what it did with the mappings of the sources (B09). {message} is the result itself.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.migrateMappings', N'en', N'Source mappings moved to the new version: {mappingsRemapped}; paused mappings left on the old version: {mappingsPaused}. {message}', 1)
  ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.migrateMappings', N'ru', N'Сопоставлений источников перенесено на новую версию: {mappingsRemapped}; приостановленных осталось на старой версии: {mappingsPaused}. {message}'),
    (N'jobs.migrateMappings', N'kz', N'Жаңа нұсқаға көшірілген дереккөз сәйкестендірулері: {mappingsRemapped}; ескі нұсқада қалған тоқтатылғандары: {mappingsPaused}. {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
