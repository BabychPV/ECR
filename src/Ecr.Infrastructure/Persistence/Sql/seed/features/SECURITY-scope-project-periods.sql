-- SECURITY:scope-project-periods ── ✎ project-window (перехід року, варіант B): власні межі періодів проєктів в області ролі ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'security.scopeProjectPeriods', N'en', N'Own period limits of individual projects (set by the year rollover, kept as they are on save):', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'security.scopeProjectPeriods', N'ru', N'Собственные границы периодов отдельных проектов (заданы переходом года, при сохранении не меняются):'),
    (N'security.scopeProjectPeriods', N'kz', N'Жекелеген жобалардың өз кезең шектері (жыл ауысуымен қойылған, сақтағанда өзгермейді):')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SECURITY:scope-project-periods ── кінець секції ──
