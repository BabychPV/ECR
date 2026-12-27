-- CALC:month-without-result -- the log entry "results are out of date" after a change of the document header: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.HeaderChanged', N'ru', N'Изменена шапка документа'),
    (N'audit.originLabel.HeaderChanged', N'kz', N'Құжат тақырыбы өзгертілді'),
    (N'inspector.resultsOutOfDateHeaderHint', N'ru', N'После последнего расчёта этого периода изменили шапку документа, поэтому числа листа могли устареть. Система пересчитывает период сама. Если отметка остаётся, расчёт завершился ошибкой или был остановлен: пересчитайте период кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateHeaderHint', N'kz', N'Осы кезеңнің соңғы есебінен кейін құжат тақырыбы өзгертілді, сондықтан парақтың сандары ескірген болуы мүмкін. Жүйе кезеңді өзі қайта есептейді. Белгі қалып қойса, есептеу қатемен аяқталды немесе тоқтатылды: кезеңді «Қайта есептеу» батырмасымен қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.HeaderChanged', N'en', N'Document header changed', 1),
    (N'inspector.resultsOutOfDateHeaderHint', N'en', N'The header of the document was changed after the last calculation of this period, so the numbers of the sheet may be out of date. The system recalculates the period by itself. If the mark stays, the calculation failed or was stopped: recalculate the period with the Recalculate button.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:month-without-result -- changed text of an existing key: the mark is written by the publication itself too --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'inspector.resultsOutOfDateMethodologyHint', N'en', N'A new version of a methodology was published while the month was closed with its project. The system recalculates the month by itself. If the mark stays, recalculate the month with the Recalculate button.', N'A new version of a methodology is in force in this period and was published after its last calculation, so the numbers of the sheet are out of date. The system recalculates the period by itself. If the mark stays, the calculation failed or was stopped: recalculate the period with the Recalculate button.'),
    (N'inspector.resultsOutOfDateMethodologyHint', N'ru', N'Пока месяц был закрыт вместе с проектом, опубликовали новую версию методологии. Система пересчитывает месяц сама. Если отметка остаётся, пересчитайте месяц кнопкой «Пересчитать».', N'После последнего расчёта этого периода опубликована новая версия методологии, которая в нём действует, поэтому числа листа устарели. Система пересчитывает период сама. Если отметка остаётся, расчёт завершился ошибкой или был остановлен: пересчитайте период кнопкой «Пересчитать».'),
    (N'inspector.resultsOutOfDateMethodologyHint', N'kz', N'Ай жобамен бірге жабық тұрғанда әдістеменің жаңа нұсқасы жарияланды. Жүйе айды өзі қайта есептейді. Белгі қалып қойса, айды «Қайта есептеу» батырмасымен қайта есептеңіз.', N'Осы кезеңнің соңғы есебінен кейін онда қолданылатын әдістеменің жаңа нұсқасы жарияланды, сондықтан парақтың сандары ескірген. Жүйе кезеңді өзі қайта есептейді. Белгі қалып қойса, есептеу қатемен аяқталды немесе тоқтатылды: кезеңді «Қайта есептеу» батырмасымен қайта есептеңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- CALC:month-without-result -- end of section --
