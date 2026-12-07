-- HELP:user-guide ── ru/kz: кнопка «Справка» у шапці й заголовок сторінки довідки; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'help.title', N'ru', N'Справка'),
    (N'help.title', N'kz', N'Анықтама')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- HELP:user-guide ── кінець секції ──

-- HELP:user-guide ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'help.title', N'en', N'Help', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- HELP:user-guide ── кінець секції ──
