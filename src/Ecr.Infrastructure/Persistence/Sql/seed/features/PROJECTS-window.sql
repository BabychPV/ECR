-- PROJECTS:window ── ✎ project-window (етап 2, §5.2 п. 7): повторне відкриття не далі кінця вікна проєкту ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRD-0422.reopenUntilAfterWindow', N'en', N'The reopen deadline {until} is later than the end of the project window {windowEnd}. Choose a moment within the project window.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRD-0422.reopenUntilAfterWindow', N'ru', N'Срок переоткрытия {until} позже конца окна проекта {windowEnd}. Выберите момент в пределах окна проекта.'),
    (N'err.ECR-PRD-0422.reopenUntilAfterWindow', N'kz', N'{until} қайта ашу мерзімі жоба терезесінің соңынан ({windowEnd}) кеш. Жоба терезесі шегіндегі уақытты таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:window ── кінець секції ──
