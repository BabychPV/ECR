-- CALC:approved-numbers-label -- the Audit page: what an approval and a calculation write down about the numbers of approved sheets.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'audit.operationLabel.ApprovedNumbers', N'en', N'Calculation time of approved numbers recorded', 1),
    (N'audit.operationLabel.NumbersChanged', N'en', N'Calculated numbers changed', 1),
    (N'audit.entityLabel.SheetRecalc', N'en', N'Calculation of a sheet', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'audit.operationLabel.ApprovedNumbers', N'ru', N'Записано время расчёта утверждённых чисел'),
    (N'audit.operationLabel.ApprovedNumbers', N'kz', N'Бекітілген сандардың есептелген уақыты жазылды'),
    (N'audit.operationLabel.NumbersChanged', N'ru', N'Рассчитанные числа изменились'),
    (N'audit.operationLabel.NumbersChanged', N'kz', N'Есептелген сандар өзгерді'),
    (N'audit.entityLabel.SheetRecalc', N'ru', N'Расчёт листа'),
    (N'audit.entityLabel.SheetRecalc', N'kz', N'Парақты есептеу')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
