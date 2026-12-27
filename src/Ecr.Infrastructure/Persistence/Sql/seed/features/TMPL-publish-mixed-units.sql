-- TMPL:publish-mixed-units ── ru/kz: formulas that combine amounts of rows with different units (F264); en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'templates.mixedUnits.title', N'ru', N'Формулы с разными единицами'),
    (N'templates.mixedUnits.title', N'kz', N'Бірліктері әртүрлі формулалар'),
    (N'templates.mixedUnits.count', N'ru', N'Формулы объединяют или сравнивают количества в разных единицах: {count}'),
    (N'templates.mixedUnits.count', N'kz', N'Формулалар әртүрлі бірліктегі мөлшерлерді біріктіреді немесе салыстырады: {count}'),
    (N'templates.mixedUnits.units', N'ru', N'Единицы строк: {units}.'),
    (N'templates.mixedUnits.units', N'kz', N'Жолдардың бірліктері: {units}.'),
    (N'templates.mixedUnits.chosen', N'ru', N'Единица выбирается в каждой строке документа, поэтому у строк могут быть разные единицы.'),
    (N'templates.mixedUnits.chosen', N'kz', N'Бірлік құжаттың әр жолында таңдалады, сондықтан жолдардың бірліктері әртүрлі болуы мүмкін.'),
    (N'templates.mixedUnits.unitsAndChosen', N'ru', N'Единицы: {units}. В некоторых строках единица выбирается в документе и может быть другой.'),
    (N'templates.mixedUnits.unitsAndChosen', N'kz', N'Бірліктер: {units}. Кейбір жолдарда бірлік құжатта таңдалады және басқа болуы мүмкін.'),
    (N'templates.mixedUnits.whatToDo', N'ru', N'Числа берутся как есть. Приведите их в формуле к одной единице функцией CONVERT. Публиковать можно и так.'),
    (N'templates.mixedUnits.whatToDo', N'kz', N'Сандар сол күйінде алынады. Формулада оларды CONVERT функциясымен бір бірлікке келтіріңіз. Бұлай да жариялауға болады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- TMPL:publish-mixed-units ── end ──
-- TMPL:publish-mixed-units ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'templates.mixedUnits.title', N'en', N'Formulas with different units', 1),
    (N'templates.mixedUnits.count', N'en', N'Formulas combine or compare amounts in different units: {count}', 1),
    (N'templates.mixedUnits.units', N'en', N'Units of the rows: {units}.', 1),
    (N'templates.mixedUnits.chosen', N'en', N'The unit is chosen in each row of the document, so the rows can have different units.', 1),
    (N'templates.mixedUnits.unitsAndChosen', N'en', N'Units: {units}. In some rows the unit is chosen in the document and can be another one.', 1),
    (N'templates.mixedUnits.whatToDo', N'en', N'The numbers are taken as they are. Convert them to one unit in the formula with CONVERT. You can still publish.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- TMPL:publish-mixed-units ── end ──
