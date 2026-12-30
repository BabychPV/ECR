-- COMMON:project-moving -- F380: a page opened while its project is being moved to another version of the template
-- kz: a working translation, for the terminologist to check.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'common.projectMoving', N'ru', N'Проект переводится на новую версию шаблона. Когда это закончится, данные появятся здесь сами.'),
    (N'common.projectMoving', N'kz', N'Жоба үлгінің жаңа нұсқасына ауыстырылуда. Бұл аяқталғанда, деректер осында өздігінен пайда болады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'common.projectMoving', N'en', N'The project is being moved to a new version of the template. When that is finished, the data will appear here by itself.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
