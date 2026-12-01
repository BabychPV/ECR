-- DOCUX:validate-toast ── b26 validate-vs-issues: тост «Validate» узгоджений з лічильником Issues; ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.validation.clean', N'ru', N'Проверены правила данных и расчёт: замечаний нет.'),
    (N'document.validation.clean', N'kz', N'Деректер ережелері мен есептеу тексерілді: ескертулер жоқ.'),
    (N'document.validation.issuesErrors', N'ru', N'Правила данных: ошибок нет. В «Замечаниях» остаётся ошибок: {count} (расчёт, обязательные ячейки) — откройте «Замечания».'),
    (N'document.validation.issuesErrors', N'kz', N'Деректер ережелері: қате жоқ. «Ескертпелерде» қателер қалды: {count} (есептеу, міндетті ұяшықтар) — «Ескертпелерді» ашыңыз.'),
    (N'document.validation.issuesWarnings', N'ru', N'Правила данных: ошибок нет. В «Замечаниях» остаётся предупреждений: {count}.'),
    (N'document.validation.issuesWarnings', N'kz', N'Деректер ережелері: қате жоқ. «Ескертпелерде» ескертулер қалды: {count}.'),
    (N'document.validation.errorsIssues', N'ru', N'Проверка нашла ошибок: {count}. Кроме них в «Замечаниях» ещё пунктов: {issues} (расчёт, обязательные ячейки).'),
    (N'document.validation.errorsIssues', N'kz', N'Тексеру {count} қате тапты. Одан бөлек «Ескертпелерде» тағы {issues} тармақ бар (есептеу, міндетті ұяшықтар).')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.validation.clean', N'en', N'Data rules and calculation checked: no issues.', 1),
    (N'document.validation.issuesErrors', N'en', N'Data rules: no errors. Issues still lists {count} error(s) (calculation, required cells) — open Issues.', 1),
    (N'document.validation.issuesWarnings', N'en', N'Data rules: no errors. Issues still lists {count} warning(s).', 1),
    (N'document.validation.errorsIssues', N'en', N'Validation found {count} error(s). Issues also lists {issues} more item(s) (calculation, required cells).', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOCUX:validate-toast ── кінець секції ──
