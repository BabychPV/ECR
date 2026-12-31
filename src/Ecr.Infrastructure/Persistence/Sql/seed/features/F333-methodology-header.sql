-- F333:methodology-header ── a methodology of formulas does not get the document header; a script does (F400), but not for events of PI. ──
-- ⚠ kz — working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'script.unknownHeaderField', N'ru', N'В шапке шаблона {template} нет поля «{field}».'),
    (N'script.unknownHeaderField', N'kz', N'{template} үлгісінің тақырыбында «{field}» өрісі жоқ.'),
    (N'script.headerNotAvailable', N'ru', N'Строки этого скрипта — события PI, документа у них нет: прочитать header.{field} нельзя.'),
    (N'script.headerNotAvailable', N'kz', N'Бұл скрипттің жолдары — PI оқиғалары, олардың құжаты жоқ: header.{field} оқылмайды.'),
    (N'expr.headerInMethodology', N'ru', N'Методология на формулах не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.'),
    (N'expr.headerInMethodology', N'kz', N'Формулалармен жазылған әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.'),
    (N'publish.problem.headerInFormula', N'ru', N'Формула {formula}: методология на формулах не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.'),
    (N'publish.problem.headerInFormula', N'kz', N'{formula} формуласы: формулалармен жазылған әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'script.unknownHeaderField', N'en', N'The header of the template {template} has no field "{field}".', 1),
    (N'script.headerNotAvailable', N'en', N'The rows of this script are events of PI, they have no document: header.{field} cannot be read.', 1),
    (N'expr.headerInMethodology', N'en', N'A methodology of formulas does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.', 1),
    (N'publish.problem.headerInFormula', N'en', N'Formula {formula}: a methodology of formulas does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- Changed texts (F400): the epilogue replaces a text only while the base still has the old one.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'script.headerNotAvailable', N'en',
     N'A methodology does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.',
     N'The rows of this script are events of PI, they have no document: header.{field} cannot be read.'),
    (N'script.headerNotAvailable', N'ru',
     N'Методология не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.',
     N'Строки этого скрипта — события PI, документа у них нет: прочитать header.{field} нельзя.'),
    (N'script.headerNotAvailable', N'kz',
     N'Әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.',
     N'Бұл скрипттің жолдары — PI оқиғалары, олардың құжаты жоқ: header.{field} оқылмайды.'),
    (N'expr.headerInMethodology', N'en',
     N'A methodology does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.',
     N'A methodology of formulas does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.'),
    (N'expr.headerInMethodology', N'ru',
     N'Методология не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.',
     N'Методология на формулах не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.'),
    (N'expr.headerInMethodology', N'kz',
     N'Әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.',
     N'Формулалармен жазылған әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.'),
    (N'publish.problem.headerInFormula', N'en',
     N'Formula {formula}: a methodology does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.',
     N'Formula {formula}: a methodology of formulas does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.'),
    (N'publish.problem.headerInFormula', N'ru',
     N'Формула {formula}: методология не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.',
     N'Формула {formula}: методология на формулах не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.'),
    (N'publish.problem.headerInFormula', N'kz',
     N'{formula} формуласы: әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.',
     N'{formula} формуласы: формулалармен жазылған әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- F333:methodology-header ── кінець секції ──
