-- F332:methodology-result-reads ── a template formula, a relation that sums and DOCVALUE take stored cells; a methodology's result is not stored
-- in one, so such a read is refused with the name of the column and what to do instead. ──
-- ⚠ kz — working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'expr.ref.methodologyResultColumn', N'ru', N'Колонку «{column}» таблицы «{table}» заполняет методология, и формула шаблона её результатов не видит: сумма была бы 0. Сделайте этот расчёт в методологии.'),
    (N'expr.ref.methodologyResultColumn', N'kz', N'«{table}» кестесінің «{column}» бағанын әдістеме толтырады, ал үлгі формуласы оның нәтижелерін көрмейді: қосынды 0 болар еді. Бұл есептеуді әдістемеде жасаңыз.'),
    (N'expr.ref.methodologyResultRow', N'ru', N'Строку «{row}» таблицы «{table}» в колонке «{column}» заполняет методология, и формула шаблона её результатов не видит: сумма была бы 0. Сделайте этот расчёт в методологии или задайте формулу только строкам без таких результатов.'),
    (N'expr.ref.methodologyResultRow', N'kz', N'«{table}» кестесіндегі «{row}» жолын «{column}» бағанында әдістеме толтырады, ал үлгі формуласы оның нәтижелерін көрмейді: қосынды 0 болар еді. Бұл есептеуді әдістемеде жасаңыз немесе формуланы тек мұндай нәтижелері жоқ жолдарға беріңіз.'),
    (N'err.ECR-TMPL-0422.relationReadsMethodologyResult', N'ru', N'Связь {relationCode}: колонку «{column}» таблицы «{table}» заполняет методология, и связь, которая суммирует, её результатов не видит. Сделайте эту сумму в методологии.'),
    (N'err.ECR-TMPL-0422.relationReadsMethodologyResult', N'kz', N'{relationCode} байланысы: «{table}» кестесінің «{column}» бағанын әдістеме толтырады, ал қосындылайтын байланыс оның нәтижелерін көрмейді. Бұл қосындыны әдістемеде жасаңыз.'),
    (N'expr.sourceTableResultColumns', N'ru', N'Месячные колонки {columns} таблицы «{table}» шаблона «{template}» заполняет методология, и {function} её результатов не видит. Читайте введённые значения и сделайте этот расчёт в методологии.'),
    (N'expr.sourceTableResultColumns', N'kz', N'«{template}» үлгісінің «{table}» кестесіндегі {columns} айлық бағандарын әдістеме толтырады, ал {function} оның нәтижелерін көрмейді. Енгізілген мәндерді оқып, бұл есептеуді әдістемеде жасаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'expr.ref.methodologyResultColumn', N'en', N'A methodology fills column "{column}" of table "{table}", and a template formula does not see its results: a sum would be 0. Do this calculation in the methodology.', 1),
    (N'expr.ref.methodologyResultRow', N'en', N'A methodology fills row "{row}" of table "{table}" in column "{column}", and a template formula does not see its results: a sum would be 0. Do this calculation in the methodology, or give the formula only to rows without such results.', 1),
    (N'err.ECR-TMPL-0422.relationReadsMethodologyResult', N'en', N'Relation {relationCode}: a methodology fills column "{column}" of table "{table}", and a relation that sums does not see its results. Do this sum in the methodology.', 1),
    (N'expr.sourceTableResultColumns', N'en', N'A methodology fills the month columns {columns} of table "{table}" of template "{template}", and {function} does not see its results. Read the input values and do this calculation in the methodology.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- F332:methodology-result-reads ── кінець секції ──
