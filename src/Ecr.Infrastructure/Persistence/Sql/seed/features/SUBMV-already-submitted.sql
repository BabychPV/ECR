-- SUBMV:already-submitted ── ru/kz: місяць уже подано в іншому вікні — зрозуміле слово замість «лише чернетку…» (картка submitted-months-view AC-3) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.submitAlreadySubmitted', N'ru', N'Этот месяц уже подан. Состояния обновлены.'),
    (N'workflow.submitAlreadySubmitted', N'kz', N'Бұл ай бұрын тапсырылған. Күйлер жаңартылды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SUBMV:already-submitted ── кінець секції ──

-- SUBMV:already-submitted ── en: той самий текст; ru/kz — порцією SUBMV:already-submitted вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.submitAlreadySubmitted', N'en', N'This month is already submitted. The statuses were refreshed.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SUBMV:already-submitted ── кінець секції ──
