-- RPT:state-names ── F170: names of the kinds rpt.v_StateName gives to reports (the other states and kinds have theirs) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'enum.rowKind.Total', N'en', N'Total', 1),
    (N'enum.resultKind.Output', N'en', N'Result', 1),
    (N'enum.resultKind.Intermediate', N'en', N'Intermediate value', 1),
    (N'enum.columnKind.Month', N'en', N'Month', 1),
    (N'enum.columnKind.YearOfMonths', N'en', N'Calculated from months', 1),
    (N'enum.columnKind.Common', N'en', N'Not by month', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'enum.rowKind.Total', N'ru', N'Итого'),
    (N'enum.rowKind.Total', N'kz', N'Жиыны'),
    (N'enum.resultKind.Output', N'ru', N'Результат'),
    (N'enum.resultKind.Output', N'kz', N'Нәтиже'),
    (N'enum.resultKind.Intermediate', N'ru', N'Промежуточное значение'),
    (N'enum.resultKind.Intermediate', N'kz', N'Аралық мән'),
    (N'enum.columnKind.Month', N'ru', N'Месяц'),
    (N'enum.columnKind.Month', N'kz', N'Ай'),
    (N'enum.columnKind.YearOfMonths', N'ru', N'Рассчитано по месяцам'),
    (N'enum.columnKind.YearOfMonths', N'kz', N'Айлар бойынша есептелген'),
    (N'enum.columnKind.Common', N'ru', N'Не по месяцам'),
    (N'enum.columnKind.Common', N'kz', N'Айларға бөлінбейді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RPT:state-names ── кінець секції ──
