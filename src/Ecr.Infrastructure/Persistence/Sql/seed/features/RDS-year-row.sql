-- RDS:year-row -- a data set over a year sheet: one row a year in the "Table rows" form (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'rds.check.yearRowBounds', N'ru', N'Эта таблица хранит весь год в одной строке, поэтому месяцы не могут быть её границами. Выберите «Строки по месяцам» или границы с января по декабрь.'),
    (N'rds.check.yearRowBounds', N'kz', N'Бұл кесте бүкіл жылды бір жолда сақтайды, сондықтан айлар оның шегі бола алмайды. «Айлар бойынша жолдар» нысанын немесе қаңтардан желтоқсанға дейінгі шекті таңдаңыз.'),
    (N'rds.check.yearRowBoundsWhole', N'ru', N'Эта таблица хранит весь год в одной строке, поэтому месяцы не могут быть её границами. Выберите границы с января по декабрь.'),
    (N'rds.check.yearRowBoundsWhole', N'kz', N'Бұл кесте бүкіл жылды бір жолда сақтайды, сондықтан айлар оның шегі бола алмайды. Қаңтардан желтоқсанға дейінгі шекті таңдаңыз.'),
    (N'rds.check.monthColumnsLeft', N'ru', N'«Строки по месяцам» не разделяют эти колонки месяцев таблицы {table}: {columns}. Они попадают в строки без месяца. Свяжите их с месяцами в шаблоне или возьмите их в форме «Строки таблицы».'),
    (N'rds.check.monthColumnsLeft', N'kz', N'«Айлар бойынша жолдар» нысаны {table} кестесінің мына ай бағандарын бөлмейді: {columns}. Олар айы жоқ жолдарға түседі. Оларды үлгіде айлармен байланыстырыңыз немесе «Кесте жолдары» нысанынан алыңыз.'),
    (N'rds.check.monthNamesOther', N'ru', N'В шаблоне у некоторых колонок месяцев таблицы {table} два имени, используется первое: {names}.'),
    (N'rds.check.monthNamesOther', N'kz', N'Үлгіде {table} кестесінің кейбір ай бағандарының екі атауы бар, біріншісі қолданылады: {names}.'),
    (N'err.ECR-RDS-0422.yearRowWhole', N'ru', N'Источник хранит весь год в одной строке, поэтому за отдельные месяцы показать нечего. Покажите весь год.'),
    (N'err.ECR-RDS-0422.yearRowWhole', N'kz', N'Дереккөз бүкіл жылды бір жолда сақтайды, сондықтан жеке айлар бойынша көрсететін ештеңе жоқ. Бүкіл жылды көрсетіңіз.'),
    (N'err.ECR-RDS-0422.yearRowMonths', N'ru', N'Источник хранит весь год в одной строке, поэтому за отдельные месяцы показать нечего. Чтобы выбирать по месяцам, возьмите для него «Строки по месяцам» или покажите весь год.'),
    (N'err.ECR-RDS-0422.yearRowMonths', N'kz', N'Дереккөз бүкіл жылды бір жолда сақтайды, сондықтан жеке айлар бойынша көрсететін ештеңе жоқ. Айлар бойынша таңдау үшін «Айлар бойынша жолдар» нысанын алыңыз немесе бүкіл жылды көрсетіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'rds.check.yearRowBounds', N'en', N'This table keeps a whole year in one row, so months cannot be its bounds. Choose "Rows by month", or bounds from January to December.', 1),
    (N'rds.check.yearRowBoundsWhole', N'en', N'This table keeps a whole year in one row, so months cannot be its bounds. Choose bounds from January to December.', 1),
    (N'rds.check.monthColumnsLeft', N'en', N'"Rows by month" does not split these month columns of table {table}: {columns}. They come in the rows without a month. Link them by month in the template, or take them from "Table rows".', 1),
    (N'rds.check.monthNamesOther', N'en', N'The template gives some month columns of table {table} two names; the first is used: {names}.', 1),
    (N'err.ECR-RDS-0422.yearRowWhole', N'en', N'The source keeps a whole year in one row, so there is nothing to show for some of its months. Show the whole year.', 1),
    (N'err.ECR-RDS-0422.yearRowMonths', N'en', N'The source keeps a whole year in one row, so there is nothing to show for some of its months. To choose by month, use "Rows by month" for it, or show the whole year.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'reportDatasets.pick.shapeHint', N'en', N'One row per table row, or one row per table row and month.', N'One row per table row, or one row per table row and month. In "Table rows" a table that holds a whole year gives one row a year, approved only when all its months with values are.'),
    (N'reportDatasets.pick.shapeHint', N'ru', N'Одна строка на строку таблицы или одна строка на строку таблицы и месяц.', N'Одна строка на строку таблицы или одна строка на строку таблицы и месяц. В форме «Строки таблицы» таблица на весь год даёт одну строку в год; она утверждена, только когда утверждены все её месяцы со значениями.'),
    (N'reportDatasets.pick.shapeHint', N'kz', N'Кестенің әр жолына бір жол немесе кестенің әр жолы мен айына бір жол.', N'Кестенің әр жолына бір жол немесе кестенің әр жолы мен айына бір жол. «Кесте жолдары» нысанында бүкіл жылға арналған кесте жылына бір жол береді; ол мәні бар барлық айлары бекітілгенде ғана бекітілген болады.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- RDS:year-row -- end --
