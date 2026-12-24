-- JOBS:registry-use-completion -- fx-registry-use-complete: the job that records which registries published versions read --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.kind.registryUseCompletion', N'ru', N'Учёт справочников в опубликованных версиях'),
    (N'jobs.kind.registryUseCompletion', N'kz', N'Жарияланған нұсқалардағы анықтамалықтарды есепке алу')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.kind.registryUseCompletion', N'en', N'Record registries read by published versions', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
