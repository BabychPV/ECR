-- COLL:ui-grid-paging ── ru/kz: DESIGN-doc-server-paging §1 — строка большой таблицы, ещё не загруженная при прокрутке (серый заполнитель); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.rowLoading', N'ru', N'Строка загружается — её можно будет изменить, как только она появится.'),
    (N'grid.rowLoading', N'kz', N'Жол жүктелуде — ол пайда болғанда оны өзгертуге болады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:ui-grid-paging ── кінець секції ──

-- COLL:ui-grid-paging ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.rowLoading', N'en', N'This row is loading — you can change it as soon as it appears.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:ui-grid-paging ── кінець секції ──
