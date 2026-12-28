-- PROJECTS:archive-readiness-not-named -- the panel of the archive counts the sheets it does not name.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.archiveReadiness.notNamed', N'en', N'Sheet-periods that also hold the year, whose names are not shown to you: {count}.', 1),
    (N'notifications.projectArchiveNotReady.notShown', N'en', N'... and {count} more, not shown to you.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.archiveReadiness.notNamed', N'ru', N'Год держат и листы×периоды, названия которых вам не показаны: {count}.'),
    (N'projects.archiveReadiness.notNamed', N'kz', N'Жылды атаулары сізге көрсетілмейтін парақ×кезеңдер де ұстап тұр: {count}.'),
    (N'notifications.projectArchiveNotReady.notShown', N'ru', N'... и ещё {count}, вам они не показаны.'),
    (N'notifications.projectArchiveNotReady.notShown', N'kz', N'... және тағы {count}, олар сізге көрсетілмейді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'err.ECR-REQ-0422.waiverSheetNotInDocument', N'en', N'This sheet is not part of document {document}.'),
    (N'err.ECR-REQ-0422.waiverSheetNotInDocument', N'ru', N'Этого листа нет в составе документа {document}.'),
    (N'err.ECR-REQ-0422.waiverSheetNotInDocument', N'kz', N'Бұл парақ {document} құжатының құрамында жоқ.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-readiness-not-named -- end of the section.
