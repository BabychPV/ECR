-- TMPL:frozen-by-database -- the database refused to change the structure of a published template version: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0409.frozenByDatabase', N'ru', N'Структуру опубликованной или выведенной из обращения версии шаблона изменить нельзя: по ней рассчитаны документы. Клонируйте версию, внесите изменения в черновик и опубликуйте его.'),
    (N'err.ECR-TMPL-0409.frozenByDatabase', N'kz', N'Жарияланған немесе айналымнан шығарылған үлгі нұсқасының құрылымын өзгертуге болмайды: құжаттар сол бойынша есептелген. Нұсқаны клондап, өзгерістерді жобаға енгізіңіз де, оны жариялаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0409.frozenByDatabase', N'en', N'The structure of a published or withdrawn template version cannot be changed: documents are calculated by it. Clone the version, make the changes in the draft and publish it.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- TMPL:frozen-by-database -- end of section --
