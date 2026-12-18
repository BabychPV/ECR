-- CALC:editconstant-removed ── 18.12 (integ-ms-script-rules, людина: «право прибрати»): назва прибраного права
-- `Calculation.EditConstant` (право й роздачі видаляє 00-prelude.sql) ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'permission.Calculation.EditConstant', N'en', N'Edit methodology constants'),
    (N'permission.Calculation.EditConstant', N'ru', N'Изменение констант методики'),
    (N'permission.Calculation.EditConstant', N'kz', N'Әдістеме константаларын өңдеу')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- CALC:editconstant-removed ── кінець секції ──
