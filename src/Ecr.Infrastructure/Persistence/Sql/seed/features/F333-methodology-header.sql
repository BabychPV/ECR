-- F333:methodology-header ── a methodology does not get the document header; the refusal names the way that works. ──
-- ⚠ kz — working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'script.headerNotAvailable', N'ru', N'Методология не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.'),
    (N'script.headerNotAvailable', N'kz', N'Әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.'),
    (N'expr.headerInMethodology', N'ru', N'Методология не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.'),
    (N'expr.headerInMethodology', N'kz', N'Әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.'),
    (N'publish.problem.headerInFormula', N'ru', N'Формула {formula}: методология не получает шапку документа, поэтому прочитать «{field}» нельзя. Добавьте в шаблон колонку с формулой HDR.{field} и читайте эту колонку.'),
    (N'publish.problem.headerInFormula', N'kz', N'{formula} формуласы: әдістеме құжаттың тақырыбын алмайды, сондықтан «{field}» оқылмайды. Үлгіге HDR.{field} формуласы бар баған қосып, сол бағанды оқыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'script.headerNotAvailable', N'en', N'A methodology does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.', 1),
    (N'expr.headerInMethodology', N'en', N'A methodology does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.', 1),
    (N'publish.problem.headerInFormula', N'en', N'Formula {formula}: a methodology does not get the document header, so it cannot read "{field}". Add a column to the template with the formula HDR.{field} and read that column.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- F333:methodology-header ── кінець секції ──
