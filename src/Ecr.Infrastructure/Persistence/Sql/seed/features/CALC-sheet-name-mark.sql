-- CALC:sheet-name-mark -- the log entry "results are out of date" after a change of the name of a sheet: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.originLabel.SheetNameChanged', N'ru', N'Изменено название листа'),
    (N'audit.originLabel.SheetNameChanged', N'kz', N'Парақ атауы өзгертілді'),
    (N'inspector.resultsOutOfDateSheetNameHint', N'ru', N'После последнего расчёта этого периода изменили название листа, поэтому числа, которые его используют, могли устареть. Система пересчитывает период сама. Если отметка остаётся, нажмите «Пересчитать» для этого периода.'),
    (N'inspector.resultsOutOfDateSheetNameHint', N'kz', N'Осы кезеңнің соңғы есебінен кейін парақ атауы өзгертілді, сондықтан оны пайдаланатын сандар ескірген болуы мүмкін. Жүйе кезеңді өзі қайта есептейді. Белгі қалып қойса, осы кезең үшін «Қайта есептеу» батырмасын басыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.originLabel.SheetNameChanged', N'en', N'Sheet name changed', 1),
    (N'inspector.resultsOutOfDateSheetNameHint', N'en', N'The name of a sheet was changed after the last calculation of this period, so numbers that use it may be out of date. The system recalculates the period by itself. If the mark stays, press Recalculate for this period.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:sheet-name-mark -- end of section --
