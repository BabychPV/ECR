-- Q17:hidden-warning -- ru/kz: submit, warnings in cells the submitter may not see (`ValidationMessageTemplates.HiddenWarning`) --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'validation.submit.hiddenWarning', N'ru', N'Есть также предупреждения в ячейках, которые вам не видны. Перед подтверждением уточните их у владельца проекта.'),
    (N'validation.submit.hiddenWarning', N'kz', N'Сізге көрінбейтін ұяшықтарда да ескертулер бар. Растамас бұрын олар туралы жоба иесінен сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- Q17:hidden-warning -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'validation.submit.hiddenWarning', N'en', N'There are also warnings in cells you cannot see. Before you confirm, ask the project owner about them.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
