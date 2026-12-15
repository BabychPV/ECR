-- DOCUX:validate-toast ── b26 validate-vs-issues: тост «Validate» узгоджений з лічильником Issues; ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.validation.clean', N'ru', N'Проверены правила данных и расчёт: замечаний нет.'),
    (N'document.validation.clean', N'kz', N'Деректер ережелері мен есептеу тексерілді: ескертулер жоқ.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.validation.clean', N'en', N'Data rules and calculation checked: no issues.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOCUX:validate-toast ── кінець секції ──
