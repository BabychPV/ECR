-- CALC:result-column-unit -- (a result is stored in the unit of its column; a pair of different dimensions is refused or named)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0422.outputUnitOfOtherDimension', N'ru', N'Выход {output} считается в {outputUnit}, а столбец {column} показывает {columnUnit}. Одно в другое не переводится, и число в столбце было бы неверным. Укажите в методике или в столбце шаблона подходящую единицу либо выберите другой столбец.'),
    (N'err.ECR-CALC-0422.outputUnitOfOtherDimension', N'kz', N'{output} шығысы {outputUnit} бірлігінде есептеледі, ал {column} бағаны {columnUnit} бірлігін көрсетеді. Бірін екіншісіне ауыстыру мүмкін емес, сондықтан бағандағы сан қате болар еді. Әдістемеде немесе үлгі бағанында сәйкес бірлікті көрсетіңіз не басқа бағанды таңдаңыз.'),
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
    (N'methodologies.bindKind.otherUnit', N'en', N'The units cannot be converted', 1),
    (N'methodologies.bindNext.otherUnit', N'en', N'The result and the column are in units of different kinds, for example tonnes and cubic metres. The number stands in the column without a conversion, so its unit is wrong. Correct the unit of the output in a new version of the methodology, or the unit of the column in a new template version.', 1),
    (N'templates.connections.otherUnit', N'en', N'The result and these columns are in units that cannot be converted to each other: {methodologies}. Correct the unit of the column here, or the unit of the output in the methodology, and publish again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALC:result-column-unit -- end --
