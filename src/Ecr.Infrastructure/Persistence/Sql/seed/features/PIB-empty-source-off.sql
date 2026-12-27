-- PIB-empty-source-off ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'cellSource.emptySourceOff', N'ru', N'Ячейка пуста, и число само не придёт: источник этой ячейки выключен. Введите число или попросите администратора, который управляет источниками сбора, включить источник.'),
    (N'cellSource.emptySourceOff', N'kz', N'Ұяшық бос, сан өздігінен келмейді: бұл ұяшықтың дереккөзі өшірілген. Санды енгізіңіз немесе жинау көздерін басқаратын әкімшіден дереккөзді қосуды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB-empty-source-off ── end of section ──
-- PIB-empty-source-off ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'cellSource.emptySourceOff', N'en', N'The cell is empty, and no number will come by itself: the source of the cell is switched off. Type the number, or ask an administrator who manages the collection sources to switch the source on.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB-empty-source-off ── end of section ──
