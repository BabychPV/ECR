-- GRID:formula-unreadable -- F132: the text of a template formula can't be read: why the cell keeps its old number, and what to do.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.calcError.cause.unreadable', N'en', N'the text of the formula can''t be read (#FORMULA); ask whoever keeps the template to correct the formula and publish a new version', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.calcError.cause.unreadable', N'ru', N'текст формулы не читается (#FORMULA); попросите ответственного за шаблон исправить формулу и опубликовать новую версию'),
    (N'grid.calcError.cause.unreadable', N'kz', N'формула мәтіні оқылмайды (#FORMULA); үлгіге жауапты адамнан формуланы түзетіп, жаңа нұсқасын жариялауды сұраңыз')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
