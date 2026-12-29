-- CALC:result-year-column -- (a publication leaves out a column kept once for the year and names it)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'publish.warning.columnOfYear', N'ru', N'Выход {output} не привязан к столбцу {table}.{column} версии шаблона {version}: столбец хранит одно значение на весь год, а результат относится к месяцу. Привяжите выход к столбцам месяцев в новой версии шаблона.'),
    (N'publish.warning.columnOfYear', N'kz', N'{output} шығысы {version} үлгі нұсқасының {table}.{column} бағанына байланыстырылмады: баған бүкіл жылға бір мән сақтайды, ал нәтиже айға тиесілі. Шығысты үлгінің жаңа нұсқасындағы ай бағандарына байланыстырыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:result-year-column -- end --

-- CALC:result-year-column -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'publish.warning.columnOfYear', N'en', N'Output {output} is not connected to column {table}.{column} of template version {version}: the column keeps one value for the whole year, and a result belongs to a month. Connect the output to month columns in a new template version.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:result-year-column -- end --
