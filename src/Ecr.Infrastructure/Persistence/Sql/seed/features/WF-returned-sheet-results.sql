-- WF:returned-sheet-results -- the log entry "results are out of date" of a sheet returned from approved: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.SheetReturned', N'ru', N'Возврат утверждённого листа'),
    (N'audit.originLabel.SheetReturned', N'kz', N'Бекітілген парақты қайтару'),
    (N'audit.originLabel.MethodologyPublished', N'ru', N'Новая версия методологии'),
    (N'audit.originLabel.MethodologyPublished', N'kz', N'Әдістеменің жаңа нұсқасы'),
    (N'inspector.resultsOutOfDateMethodologyHint', N'ru', N'После последнего расчёта этого периода опубликована новая версия методологии, которая в нём действует, поэтому числа листа устарели. Система пересчитывает период сама. Если отметка остаётся, расчёт завершился ошибкой или был остановлен: пересчитайте период кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateMethodologyHint', N'kz', N'Осы кезеңнің соңғы есебінен кейін онда қолданылатын әдістеменің жаңа нұсқасы жарияланды, сондықтан парақтың сандары ескірген. Жүйе кезеңді өзі қайта есептейді. Белгі қалып қойса, есептеу қатемен аяқталды немесе тоқтатылды: кезеңді «Қайта есептеу» батырмасымен қайта есептеңіз.'),
    (N'inspector.resultsOutOfDateReturnedHint', N'ru', N'Лист вернули в работу. Пока он был утверждён, расчёты его пропускали, поэтому система пересчитывает период сама. Если отметка остаётся, пересчитайте период кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateReturnedHint', N'kz', N'Парақ жұмысқа қайтарылды. Ол бекітілген кезде есептеулер оны өткізіп жіберді, сондықтан жүйе кезеңді өзі қайта есептейді. Белгі қалып қойса, кезеңді «Қайта есептеу» батырмасымен қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.SheetReturned', N'en', N'Approved sheet returned', 1),
    (N'audit.originLabel.MethodologyPublished', N'en', N'New methodology version', 1),
    (N'inspector.resultsOutOfDateMethodologyHint', N'en', N'A new version of a methodology is in force in this period and was published after its last calculation, so the numbers of the sheet are out of date. The system recalculates the period by itself. If the mark stays, the calculation failed or was stopped: recalculate the period with the Recalculate button.', 1),
    (N'inspector.resultsOutOfDateReturnedHint', N'en', N'The sheet was returned to work. While it was approved, calculations skipped it, so the system recalculates the period by itself. If the mark stays, recalculate the period with the Recalculate button.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- WF:returned-sheet-results -- end of section --
