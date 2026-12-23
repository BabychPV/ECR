-- fx-paste-right-after-enter: a paste right after Enter in the last row (or Tab in the last column) has no cell to go to.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.pasteNowhere', N'en', N'Nothing was pasted: there is no next cell here, and what you have just typed stays. Select a cell and paste again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.pasteNowhere', N'ru', N'Ничего не вставлено: следующей ячейки здесь нет, а только что введённое сохранено. Выберите ячейку и вставьте ещё раз.'),
    (N'grid.pasteNowhere', N'kz', N'Ештеңе қойылмады: мұнда келесі ұяшық жоқ, ал жаңа ғана терілген мән сақталды. Ұяшықты таңдап, қайта қойыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
