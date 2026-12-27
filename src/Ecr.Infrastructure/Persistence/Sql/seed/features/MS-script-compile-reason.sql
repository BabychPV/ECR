-- MS:script-compile-reason: why a script does not compile, in words ({reason} is the text of script.<code>). The older
-- scriptCompileFailed stays: jobs that failed before keep it with their own parameters.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0422.scriptDoesNotCompile', N'en', N'The script {script} does not compile. Line {line}: {reason}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0422.scriptDoesNotCompile', N'ru', N'Скрипт {script} не компилируется. Строка {line}: {reason}.'),
    (N'err.ECR-CALC-0422.scriptDoesNotCompile', N'kz', N'{script} скрипті компиляцияланбайды. {line}-жол: {reason}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
