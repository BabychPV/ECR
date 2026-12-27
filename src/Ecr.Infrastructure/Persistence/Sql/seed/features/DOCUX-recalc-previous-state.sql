-- DOCUX:recalc-previous-state ── integ-recalc-atomic-visibility (human decision 21.12): until a recalculation switches the month, its previous results are shown ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'calcStatus.previousResults', N'ru', N'прежние результаты'),
    (N'calcStatus.previousResults', N'kz', N'бұрынғы нәтижелер'),
    (N'calcStatus.previousStateShown', N'ru', N'Идёт пересчёт: показаны прежние результаты расчёта, пока не готовы новые.'),
    (N'calcStatus.previousStateShown', N'kz', N'Қайта есептеу жүріп жатыр: жаңалары дайын болғанша бұрынғы есептеу нәтижелері көрсетілген.'),
    (N'calcStatus.previousMonths', N'ru', N'Прежние результаты пока показаны за периоды: {months}.'),
    (N'calcStatus.previousMonths', N'kz', N'Бұрынғы нәтижелер әзірге көрсетілген кезеңдер: {months}.'),
    (N'calcStatus.previousUntilRead', N'ru', N'Новые результаты готовы, но в таблице ещё прежние. Они сменятся, когда закончится весь пересчёт; чтобы увидеть новые сейчас, нажмите «Обновить».'),
    (N'calcStatus.previousUntilRead', N'kz', N'Жаңа нәтижелер дайын, бірақ кестеде әлі бұрынғылары тұр. Олар бүкіл қайта есептеу аяқталғанда ауысады; жаңаларын қазір көру үшін «Жаңарту» түймесін басыңыз.'),
    (N'calcStatus.previousReading', N'ru', N'Пересчёт закончился, но в таблице ещё прежние результаты: новые читаются. Если они не появятся, нажмите «Обновить».'),
    (N'calcStatus.previousReading', N'kz', N'Қайта есептеу аяқталды, бірақ кестеде әлі бұрынғы нәтижелер тұр: жаңалары оқылып жатыр. Олар пайда болмаса, «Жаңарту» түймесін басыңыз.'),
    (N'calcStatus.previousAfterFailure', N'ru', N'Пересчёт не удался, поэтому в таблице прежние результаты.'),
    (N'calcStatus.previousAfterFailure', N'kz', N'Қайта есептеу сәтсіз аяқталды, сондықтан кестеде бұрынғы нәтижелер тұр.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'calcStatus.previousResults', N'en', N'previous results shown', 1),
    (N'calcStatus.previousStateShown', N'en', N'Recalculating: the previous calculation results are shown until the new ones are ready.', 1),
    (N'calcStatus.previousMonths', N'en', N'The previous results are still shown for: {months}.', 1),
    (N'calcStatus.previousUntilRead', N'en', N'The new results are ready, but the table still shows the previous ones. They change when the whole recalculation ends; to see the new ones now, press Refresh.', 1),
    (N'calcStatus.previousReading', N'en', N'The recalculation has ended, but the table still shows the previous results: the new ones are being read. If they do not appear, press Refresh.', 1),
    (N'calcStatus.previousAfterFailure', N'en', N'The recalculation failed, so the table shows the previous results.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOCUX:recalc-previous-state ── кінець секції ──
