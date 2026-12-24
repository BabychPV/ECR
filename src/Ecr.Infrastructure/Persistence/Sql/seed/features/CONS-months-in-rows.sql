-- CONS:months-in-rows -- fx-month-rows-two-numbers: the nightly check names year tables with months in rows that are kept month by month --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'consistency.rule.MONTHS_IN_ROWS', N'ru', N'Годовая таблица с месяцами в строках'),
    (N'consistency.rule.MONTHS_IN_ROWS', N'kz', N'Айлары жолдарда орналасқан жылдық кесте'),
    (N'consistency.finding.MONTHS_IN_ROWS_NOT_RECORDED', N'ru', N'В таблице {table} листа {sheet} (версия шаблона {versionId}) месяцы года стоят в строках, но для каждого месяца хранится своя копия. Значение, введённое в одном месяце, не видно в другом. Укажите месяц у строк таблицы в новой версии шаблона. Почему это не сделано при обновлении, написано в журнале службы.'),
    (N'consistency.finding.MONTHS_IN_ROWS_NOT_RECORDED', N'kz', N'{sheet} парағының {table} кестесінде (үлгі нұсқасы {versionId}) жыл айлары жолдарда тұр, бірақ әр ай үшін бөлек көшірме сақталады. Бір айда енгізілген мән басқа айда көрінбейді. Үлгінің жаңа нұсқасында кесте жолдарының айын көрсетіңіз. Жаңарту кезінде бұл неге жасалмағаны қызмет журналында жазылған.'),
    (N'consistency.finding.MONTHS_IN_ROWS_NOT_SHOWN', N'ru', N'Документ {documentId}, период {period}: в таблице {table} есть введённое значение, которое никому не видно. Таблица хранится одна на весь год, а значение записано в отдельную копию месяца. Сверьте таблицу с источником и введите значение заново, затем попросите администратора базы данных очистить эту копию.'),
    (N'consistency.finding.MONTHS_IN_ROWS_NOT_SHOWN', N'kz', N'{documentId} құжаты, {period} кезеңі: {table} кестесінде ешкімге көрінбейтін енгізілген мән бар. Кесте бүкіл жылға біреу ғана сақталады, ал мән айдың бөлек көшірмесіне жазылған. Кестені дереккөзбен салыстырып, мәнді қайта енгізіңіз, содан кейін дерекқор әкімшісінен осы көшірмені тазалауды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'consistency.rule.MONTHS_IN_ROWS', N'en', N'Year table with months in rows', 1),
    (N'consistency.finding.MONTHS_IN_ROWS_NOT_RECORDED', N'en', N'Table {table} of sheet {sheet} (template version {versionId}) has the months of the year in its rows, but keeps a separate copy for every month. A value entered in one month is not seen in another. Set the month of its rows in a new version of the template. The service log says why the update did not do it.', 1),
    (N'consistency.finding.MONTHS_IN_ROWS_NOT_SHOWN', N'en', N'Document {documentId}, period {period}: table {table} has an entered value that nobody can see. The table is kept once for the whole year, but the value was written into a separate copy of the month. Compare the table with its source and enter the value again, then ask the database administrator to clear that copy.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
