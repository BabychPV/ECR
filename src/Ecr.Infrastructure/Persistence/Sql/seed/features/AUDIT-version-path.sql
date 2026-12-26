-- AUDIT:version-path -- F187: the record of the path of a project through the versions of a template, as the Audit page names it.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.entityLabel.Project.VersionPath', N'en', N'Project: columns before and after a move to another template version', 1),
    (N'audit.operationLabel.VersionPathKept', N'en', N'Kept so that typed numbers are recognised after the move', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.entityLabel.Project.VersionPath', N'ru', N'Проект: колонки до и после переноса на другую версию шаблона'),
    (N'audit.entityLabel.Project.VersionPath', N'kz', N'Жоба: үлгінің басқа нұсқасына көшіруге дейінгі және кейінгі бағандар'),
    (N'audit.operationLabel.VersionPathKept', N'ru', N'Сохранено, чтобы введённые числа узнавались после переноса'),
    (N'audit.operationLabel.VersionPathKept', N'kz', N'Енгізілген сандар көшіруден кейін танылуы үшін сақталды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
