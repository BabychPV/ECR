-- RDS:report-datasets-range-check ── en: нічна перевірка «рядки поза межею джерел»; ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.kind.datasetRangeCheck',                N'en', N'Report dataset check: rows outside source bounds', 1),
    (N'reportDatasets.coverage.nightlyNever',       N'en', N'The nightly check has not covered this dataset yet.', 1),
    (N'reportDatasets.coverage.nightlyClean',       N'en', N'Nightly check, {at}: no rows outside the bounds.', 1),
    (N'reportDatasets.coverage.nightlyFound',       N'en', N'Nightly check, {at}: there is data outside source bounds. Reports do not see these rows.', 1),
    (N'reportDatasets.coverage.nightlyTruncated',   N'en', N'The list is cut short: there are more rows than shown. Run the check with the button to see all of them.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets-range-check ── кінець секції ──
-- RDS:report-datasets-range-check ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.kind.datasetRangeCheck',                N'ru', N'Проверка отчётных наборов: строки вне границ источников'),
    (N'jobs.kind.datasetRangeCheck',                N'kz', N'Есептік жиынтықтарды тексеру: дереккөз шекараларынан тыс жолдар'),
    (N'reportDatasets.coverage.nightlyNever',       N'ru', N'Ночная проверка этот набор ещё не проверяла.'),
    (N'reportDatasets.coverage.nightlyNever',       N'kz', N'Түнгі тексеру бұл жиынтықты әлі тексерген жоқ.'),
    (N'reportDatasets.coverage.nightlyClean',       N'ru', N'Ночная проверка, {at}: строк вне границ нет.'),
    (N'reportDatasets.coverage.nightlyClean',       N'kz', N'Түнгі тексеру, {at}: шекарадан тыс жолдар жоқ.'),
    (N'reportDatasets.coverage.nightlyFound',       N'ru', N'Ночная проверка, {at}: есть данные вне границ источников. Отчёты этих строк не видят.'),
    (N'reportDatasets.coverage.nightlyFound',       N'kz', N'Түнгі тексеру, {at}: дереккөз шекараларынан тыс деректер бар. Есептер бұл жолдарды көрмейді.'),
    (N'reportDatasets.coverage.nightlyTruncated',   N'ru', N'Список сокращён: строк больше, чем показано. Запустите проверку кнопкой, чтобы увидеть все.'),
    (N'reportDatasets.coverage.nightlyTruncated',   N'kz', N'Тізім қысқартылған: жолдар көрсетілгеннен көп. Барлығын көру үшін тексеруді түймемен іске қосыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets-range-check ── кінець секції ──
