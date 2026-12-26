-- RPT:state-names ── F170: names of the kinds rpt.v_StateName gives to reports (the other states and kinds have theirs) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'status.rowKind.Total', N'en', N'Total', 1),
    (N'status.resultKind.Output', N'en', N'Result', 1),
    (N'status.resultKind.Intermediate', N'en', N'Intermediate value', 1),
    (N'status.columnKind.Month', N'en', N'Month', 1),
    (N'status.columnKind.YearOfMonths', N'en', N'Calculated from months', 1),
    (N'status.columnKind.Common', N'en', N'Not by month', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'status.rowKind.Total', N'ru', N'Итого'),
    (N'status.rowKind.Total', N'kz', N'Жиыны'),
    (N'status.resultKind.Output', N'ru', N'Результат'),
    (N'status.resultKind.Output', N'kz', N'Нәтиже'),
    (N'status.resultKind.Intermediate', N'ru', N'Промежуточное значение'),
    (N'status.resultKind.Intermediate', N'kz', N'Аралық мән'),
    (N'status.columnKind.Month', N'ru', N'Месяц'),
    (N'status.columnKind.Month', N'kz', N'Ай'),
    (N'status.columnKind.YearOfMonths', N'ru', N'Рассчитано по месяцам'),
    (N'status.columnKind.YearOfMonths', N'kz', N'Айлар бойынша есептелген'),
    (N'status.columnKind.Common', N'ru', N'Не по месяцам'),
    (N'status.columnKind.Common', N'kz', N'Айларға бөлінбейді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RPT:state-names ── кінець секції ──
