-- CALC:result-column-unit -- (a result is stored in the unit of its column; a pair of different dimensions is refused or named)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0422.outputUnitOfOtherDimension', N'ru', N'Выход {output} считается в {outputUnit}, а столбец {column} показывает {columnUnit}. Одно в другое не переводится, и число в столбце было бы неверным. Укажите в методике или в столбце шаблона подходящую единицу либо выберите другой столбец.'),
    (N'err.ECR-CALC-0422.outputUnitOfOtherDimension', N'kz', N'{output} шығысы {outputUnit} бірлігінде есептеледі, ал {column} бағаны {columnUnit} бірлігін көрсетеді. Бірін екіншісіне ауыстыру мүмкін емес, сондықтан бағандағы сан қате болар еді. Әдістемеде немесе үлгі бағанында сәйкес бірлікті көрсетіңіз не басқа бағанды таңдаңыз.'),
    (N'err.ECR-CALC-0422.outputColumnsOfTwoUnits', N'ru', N'Выход {output} уже идёт в столбец {bound} этой таблицы в {boundUnit}, а столбец {column} показывает {columnUnit}. На строку хранится одно число, и в одном из столбцов оно было бы неверным. Поставьте обоим столбцам одну единицу или заведите в методике второй выход в {columnUnit}.'),
    (N'err.ECR-CALC-0422.outputColumnsOfTwoUnits', N'kz', N'{output} шығысы осы кестенің {bound} бағанына {boundUnit} бірлігінде түседі, ал {column} бағаны {columnUnit} бірлігін көрсетеді. Жолға бір ғана сан сақталады, сондықтан ол бағандардың бірінде қате болар еді. Екі бағанға бірдей бірлік қойыңыз немесе әдістемеде {columnUnit} бірлігінде екінші шығыс жасаңыз.'),
    (N'err.ECR-TMPL-0422.bindingUnitConflict', N'ru', N'В таблице {tableCode} выход {outputCode} идёт в столбцы с разными единицами: {columns}. На строку хранится одно число, и в одном из столбцов оно было бы неверным. Поставьте столбцам одну единицу или отключите лишнюю привязку на странице методики.'),
    (N'err.ECR-TMPL-0422.bindingUnitConflict', N'kz', N'{tableCode} кестесінде {outputCode} шығысы бірліктері әртүрлі бағандарға түседі: {columns}. Жолға бір ғана сан сақталады, сондықтан ол бағандардың бірінде қате болар еді. Бағандарға бірдей бірлік қойыңыз немесе әдістеме бетінде артық байланысты өшіріңіз.'),
    (N'methodologies.bindKind.severalUnits', N'ru', N'Один выход в столбцах с разными единицами'),
    (N'methodologies.bindKind.severalUnits', N'kz', N'Бір шығыс бірліктері әртүрлі бағандарда'),
    (N'methodologies.bindNext.severalUnits', N'ru', N'Столбцы одной таблицы показывают один и тот же выход в разных единицах. На строку хранится одно число, в единице выхода, поэтому в столбце с другой единицей оно неверно. Поставьте столбцам одну единицу в новой версии шаблона, заведите второй выход в методике или отключите лишнюю привязку.'),
    (N'methodologies.bindNext.severalUnits', N'kz', N'Бір кестенің бағандары бір шығысты әртүрлі бірліктерде көрсетеді. Жолға бір ғана сан, шығыс бірлігінде, сақталады, сондықтан басқа бірліктегі бағанда ол қате. Үлгінің жаңа нұсқасында бағандарға бірдей бірлік қойыңыз, әдістемеде екінші шығыс жасаңыз немесе артық байланысты өшіріңіз.'),
    (N'templates.connections.severalUnits', N'ru', N'Столбцы этой таблицы берут один и тот же результат в разных единицах, а на строку хранится одно число: {methodologies}. Поставьте им одну единицу здесь или заведите второй выход в методике и опубликуйте ещё раз.'),
    (N'templates.connections.severalUnits', N'kz', N'Бұл кестенің бағандары бір нәтижені әртүрлі бірліктерде алады, ал жолға бір ғана сан сақталады: {methodologies}. Мұнда оларға бірдей бірлік қойыңыз немесе әдістемеде екінші шығыс жасап, қайта жариялаңыз.'),
    (N'methodologies.bindKind.otherUnit', N'ru', N'Единицы не переводятся одна в другую'),
    (N'methodologies.bindKind.otherUnit', N'kz', N'Бірліктер бір-біріне ауыстырылмайды'),
    (N'methodologies.bindNext.otherUnit', N'ru', N'Результат и столбец в единицах разного вида, например в тоннах и в кубометрах. Число стоит в столбце без перевода, поэтому его единица неверна. Исправьте единицу выхода в новой версии методики или единицу столбца в новой версии шаблона.'),
    (N'methodologies.bindNext.otherUnit', N'kz', N'Нәтиже мен баған әртүрлі түрдегі бірліктерде, мысалы тоннада және текше метрде. Сан бағанда ауыстырусыз тұр, сондықтан оның бірлігі қате. Әдістеменің жаңа нұсқасында шығыс бірлігін немесе үлгінің жаңа нұсқасында баған бірлігін түзетіңіз.'),
    (N'templates.connections.otherUnit', N'ru', N'Результат и эти столбцы в единицах, которые не переводятся одна в другую: {methodologies}. Исправьте единицу столбца здесь или единицу выхода в методике и опубликуйте ещё раз.'),
    (N'templates.connections.otherUnit', N'kz', N'Нәтиже мен бұл бағандар бір-біріне ауыстырылмайтын бірліктерде: {methodologies}. Мұнда баған бірлігін немесе әдістемеде шығыс бірлігін түзетіп, қайта жариялаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALC:result-column-unit -- end --

-- CALC:result-column-unit -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0422.outputUnitOfOtherDimension', N'en', N'Output {output} is calculated in {outputUnit}, but column {column} shows {columnUnit}. One cannot be converted to the other, so the number in the column would be wrong. Set a matching unit in the methodology or in the column of the template, or choose another column.', 1),
    (N'err.ECR-CALC-0422.outputColumnsOfTwoUnits', N'en', N'Output {output} already goes to column {bound} of this table in {boundUnit}, and column {column} shows {columnUnit}. One number is stored for a row, so it would be wrong in one of the columns. Give both columns the same unit, or add a second output in {columnUnit} to the methodology.', 1),
    (N'err.ECR-TMPL-0422.bindingUnitConflict', N'en', N'In table {tableCode} output {outputCode} goes to columns with different units: {columns}. One number is stored for a row, so it would be wrong in one of the columns. Give the columns the same unit, or switch off the extra binding on the methodology page.', 1),
    (N'methodologies.bindKind.severalUnits', N'en', N'One output in columns with different units', 1),
    (N'methodologies.bindNext.severalUnits', N'en', N'Columns of one table show the same output in different units. One number is stored for a row, in the unit of the output, so it is wrong in a column with another unit. Give the columns the same unit in a new template version, add a second output to the methodology, or switch off the extra binding.', 1),
    (N'templates.connections.severalUnits', N'en', N'These columns of the table take the same result in different units, but one number is stored for a row: {methodologies}. Give them the same unit here, or add a second output to the methodology, and publish again.', 1),
    (N'methodologies.bindKind.otherUnit', N'en', N'The units cannot be converted', 1),
    (N'methodologies.bindNext.otherUnit', N'en', N'The result and the column are in units of different kinds, for example tonnes and cubic metres. The number stands in the column without a conversion, so its unit is wrong. Correct the unit of the output in a new version of the methodology, or the unit of the column in a new template version.', 1),
    (N'templates.connections.otherUnit', N'en', N'The result and these columns are in units that cannot be converted to each other: {methodologies}. Correct the unit of the column here, or the unit of the output in the methodology, and publish again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:result-column-unit -- end --
