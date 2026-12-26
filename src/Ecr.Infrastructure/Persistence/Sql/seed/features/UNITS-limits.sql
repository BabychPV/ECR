-- F82: numbers a unit makes impossible (140 vol%, a negative density): the finding, the limits of a unit, the unit of a template row.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'validation.unit.outside', N'ru', N'{row}, {column}: значение {value} {unit} невозможно, допустимо {min} – {max}. Исправьте значение или единицу в шаблоне, если она неверна.'),
    (N'validation.unit.outside', N'kz', N'{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {min} – {max}. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз.'),
    (N'validation.unit.below', N'ru', N'{row}, {column}: значение {value} {unit} невозможно, допустимо от {min}. Исправьте значение или единицу в шаблоне, если она неверна.'),
    (N'validation.unit.below', N'kz', N'{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {min} және одан жоғары. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз.'),
    (N'validation.unit.above', N'ru', N'{row}, {column}: значение {value} {unit} невозможно, допустимо до {max}. Исправьте значение или единицу в шаблоне, если она неверна.'),
    (N'validation.unit.above', N'kz', N'{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {max} және одан төмен. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз.'),
    (N'err.ECR-UOM-0422.limits.title', N'ru', N'Границы не сохранены'),
    (N'err.ECR-UOM-0422.limits.title', N'kz', N'Шектер сақталмады'),
    (N'err.ECR-UOM-0422.limits', N'ru', N'Границы единицы измерения «{code}» нельзя сохранить: наименьшее число должно быть меньше наибольшего, в каждом не больше 18 цифр до запятой и 16 после. Исправьте их или оставьте поле пустым, если границы нет.'),
    (N'err.ECR-UOM-0422.limits', N'kz', N'«{code}» өлшем бірлігінің шектерін сақтау мүмкін емес: ең кіші сан ең үлкенінен кіші болуы керек, әрқайсысында үтірге дейін ең көбі 18, одан кейін 16 цифр. Оларды түзетіңіз немесе шек болмаса, өрісті бос қалдырыңыз.'),
    (N'err.ECR-TMPL-0422.unknownRowUnit', N'ru', N'Строка «{rowName}»: единицы измерения {unitId} нет в каталоге, поэтому строка не сохранена. Выберите единицу из списка.'),
    (N'err.ECR-TMPL-0422.unknownRowUnit', N'kz', N'«{rowName}» жолы: {unitId} өлшем бірлігі каталогта жоқ, сондықтан жол сақталмады. Бірлікті тізімнен таңдаңыз.'),
    (N'usageKind.templateRow', N'ru', N'Строка шаблона'),
    (N'usageKind.templateRow', N'kz', N'Үлгі жолы'),
    (N'documents.migrateKindUnitRelabeled', N'ru', N'Указана единица, числа не меняются'),
    (N'documents.migrateKindUnitRelabeled', N'kz', N'Бірлік көрсетілді, сандар өзгермейді'),
    (N'rows.unit', N'ru', N'Единица измерения'),
    (N'rows.unit', N'kz', N'Өлшем бірлігі'),
    (N'rows.unitHint', N'ru', N'Для таблицы, где в каждой строке своя величина, например компонент газа: единица всех чисел строки. Единица столбца важнее. Проверка найдёт числа, невозможные для этой единицы'),
    (N'rows.unitHint', N'kz', N'Әр жолында жеке шама тұрған кесте үшін, мысалы, газ компоненті: жолдағы барлық сандардың бірлігі. Бағанның өз бірлігі басым. Тексеру осы бірлік үшін мүмкін емес сандарды табады'),
    (N'rows.unitNone', N'ru', N'Без единицы'),
    (N'rows.unitNone', N'kz', N'Бірліксіз'),
    (N'units.limits', N'ru', N'Допустимые числа'),
    (N'units.limits', N'kz', N'Рұқсат етілген сандар'),
    (N'units.limitsHint', N'ru', N'Проверка документа находит числа вне этих границ в столбцах и строках с этой единицей.'),
    (N'units.limitsHint', N'kz', N'Құжатты тексеру осы бірлігі бар бағандар мен жолдардан осы шектерден тыс сандарды табады.'),
    (N'units.limitsNone', N'ru', N'Любые'),
    (N'units.limitsNone', N'kz', N'Кез келген'),
    (N'units.limitsFrom', N'ru', N'От {min}'),
    (N'units.limitsFrom', N'kz', N'{min} және одан жоғары'),
    (N'units.limitsTo', N'ru', N'До {max}'),
    (N'units.limitsTo', N'kz', N'{max} және одан төмен'),
    (N'units.limitMin', N'ru', N'Наименьшее число'),
    (N'units.limitMin', N'kz', N'Ең кіші сан'),
    (N'units.limitMax', N'ru', N'Наибольшее число'),
    (N'units.limitMax', N'kz', N'Ең үлкен сан'),
    (N'units.limitHint', N'ru', N'В этой единице. Пусто - границы нет.'),
    (N'units.limitHint', N'kz', N'Осы бірлікте. Бос болса - шек жоқ.'),
    (N'units.limitNotNumber', N'ru', N'Введите число, например 100 или 0.5, или оставьте поле пустым.'),
    (N'units.limitNotNumber', N'kz', N'Сан енгізіңіз, мысалы 100 немесе 0.5, немесе өрісті бос қалдырыңыз.')
       ) AS v ([Key], Lang, Val)
 OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'validation.unit.outside', N'en', N'{row}, {column}: {value} {unit} is not possible, allowed is {min} – {max}. Correct the value, or the unit in the template if it is wrong.', 1),
    (N'validation.unit.below', N'en', N'{row}, {column}: {value} {unit} is not possible, allowed is from {min}. Correct the value, or the unit in the template if it is wrong.', 1),
    (N'validation.unit.above', N'en', N'{row}, {column}: {value} {unit} is not possible, allowed is up to {max}. Correct the value, or the unit in the template if it is wrong.', 1),
    (N'err.ECR-UOM-0422.limits.title', N'en', N'The limits are not saved', 1),
    (N'err.ECR-UOM-0422.limits', N'en', N'The limits of unit "{code}" can''t be saved: the least number must be below the greatest one, each with at most 18 digits before the decimal point and 16 after it. Correct them, or leave a field empty for no limit.', 1),
    (N'err.ECR-TMPL-0422.unknownRowUnit', N'en', N'Row "{rowName}": unit {unitId} is not in the unit catalogue, so the row was not saved. Choose a unit from the list.', 1),
    (N'usageKind.templateRow', N'en', N'Template row', 1),
    (N'documents.migrateKindUnitRelabeled', N'en', N'Unit is named, numbers stay', 1),
    (N'rows.unit', N'en', N'Unit', 1),
    (N'rows.unitHint', N'en', N'For a table with one thing per row, for example a gas component: the unit of all numbers of the row. A column with its own unit goes first. The check finds numbers this unit can''t carry', 1),
    (N'rows.unitNone', N'en', N'No unit', 1),
    (N'units.limits', N'en', N'Allowed numbers', 1),
    (N'units.limitsHint', N'en', N'The check of a document finds numbers outside these limits in columns and rows with this unit.', 1),
    (N'units.limitsNone', N'en', N'Any', 1),
    (N'units.limitsFrom', N'en', N'From {min}', 1),
    (N'units.limitsTo', N'en', N'Up to {max}', 1),
    (N'units.limitMin', N'en', N'Least number', 1),
    (N'units.limitMax', N'en', N'Greatest number', 1),
    (N'units.limitHint', N'en', N'In this unit. Empty - no limit.', 1),
    (N'units.limitNotNumber', N'en', N'Enter a number, for example 100 or 0.5, or leave the field empty.', 1)
       ) AS v ([Key], Lang, Val, Scope)
 OPTION (RECOMPILE);
GO
