-- WF:returned-sheet-results -- the log entry "results are out of date" of a sheet returned from approved: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.SheetReturned', N'ru', N'Возврат утверждённого листа'),
    (N'audit.originLabel.SheetReturned', N'kz', N'Бекітілген парақты қайтару'),
    (N'inspector.resultsOutOfDateReturnedHint', N'ru', N'Лист вернули в работу. Пока он был утверждён, расчёты его пропускали, поэтому система пересчитывает месяц сама. Если отметка остаётся, пересчитайте месяц кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateReturnedHint', N'kz', N'Парақ жұмысқа қайтарылды. Ол бекітілген кезде есептеулер оны өткізіп жіберді, сондықтан жүйе айды өзі қайта есептейді. Белгі қалып қойса, айды «Қайта есептеу» батырмасымен қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.SheetReturned', N'en', N'Approved sheet returned', 1),
    (N'inspector.resultsOutOfDateReturnedHint', N'en', N'The sheet was returned to work. While it was approved, calculations skipped it, so the system recalculates the month by itself. If the mark stays, recalculate the month with the Recalculate button.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- WF:returned-sheet-results -- end of section --
