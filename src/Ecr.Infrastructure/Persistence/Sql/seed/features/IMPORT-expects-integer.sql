-- IMPORT:expects-integer: a fraction or a number outside int32 in an integer column is refused in the preview of the import.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CELL-0422.importExpectsInteger', N'ru', N'Столбец принимает только целые числа от -2147483648 до 2147483647.'),
    (N'err.ECR-CELL-0422.importExpectsInteger', N'kz', N'Баған тек -2147483648 бен 2147483647 аралығындағы бүтін сандарды қабылдайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CELL-0422.importExpectsInteger', N'en', N'The column takes only whole numbers from -2147483648 to 2147483647.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
