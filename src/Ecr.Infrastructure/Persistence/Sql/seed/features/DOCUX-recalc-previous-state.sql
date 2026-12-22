-- DOCUX:recalc-previous-state ── integ-recalc-atomic-visibility (human decision 21.12): until a recalculation switches the month, its previous results are shown ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'calcStatus.previousResults', N'ru', N'прежние результаты'),
    (N'calcStatus.previousResults', N'kz', N'бұрынғы нәтижелер'),
    (N'calcStatus.previousStateShown', N'ru', N'Идёт пересчёт: показаны прежние результаты расчёта, пока не готовы новые.'),
    (N'calcStatus.previousStateShown', N'kz', N'Қайта есептеу жүріп жатыр: жаңалары дайын болғанша бұрынғы есептеу нәтижелері көрсетілген.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'calcStatus.previousResults', N'en', N'previous results shown', 1),
    (N'calcStatus.previousStateShown', N'en', N'Recalculating: the previous calculation results are shown until the new ones are ready.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOCUX:recalc-previous-state ── кінець секції ──
