-- FXPDB:publish-duplicate-binding ── (fx-publish-duplicate-binding: a publish does not add a second output to a bound column)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0422.twoOutputsOneColumn', N'ru', N'Колонка {column} таблицы {table} уже принимает выход {bound}: выход {output} нельзя привязать к той же колонке. Переименуйте выход или отключите лишнюю привязку.'),
    (N'err.ECR-CALC-0422.twoOutputsOneColumn', N'kz', N'{table} кестесінің {column} бағаны {bound} шығысын қабылдап тұр: {output} шығысын сол бағанға байлауға болмайды. Шығыстың атауын өзгертіңіз немесе артық байланысты өшіріңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- FXPDB:publish-duplicate-binding ── кінець секції ──

-- FXPDB:publish-duplicate-binding ── en-порція ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0422.twoOutputsOneColumn', N'en', N'Column {column} of table {table} already takes output {bound}: output {output} cannot be bound to the same column. Rename the output or switch off the extra binding.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FXPDB:publish-duplicate-binding ── кінець секції ──
