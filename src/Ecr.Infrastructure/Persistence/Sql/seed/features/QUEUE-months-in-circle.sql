-- QUEUE:months-in-circle -- fx-year-needs-no-second-press: the summary of a recalculation names the months that read each other in a circle (en)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.recalcMonthsInCircle',     N'en', N'These months read each other in a circle and their numbers keep changing, so they stay out of date: {months}. Check the formulas and methodologies that read other months.', 1),
    (N'jobs.recalcMonthsInCircleMore', N'en', N'These months read each other in a circle and their numbers keep changing, so they stay out of date: {months}. Check the formulas and methodologies that read other months. {message}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- QUEUE:months-in-circle -- ru/kz
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.recalcMonthsInCircle', N'ru', N'Эти месяцы читают друг друга по кругу, и их числа продолжают меняться, поэтому они остаются устаревшими: {months}. Проверьте формулы и методологии, которые читают другие месяцы.'),
    (N'jobs.recalcMonthsInCircle', N'kz', N'Бұл айлар бірін-бірі шеңбер бойынша оқиды және олардың сандары өзгере береді, сондықтан олар ескірген күйінде қалады: {months}. Басқа айларды оқитын формулалар мен әдістемелерді тексеріңіз.'),
    (N'jobs.recalcMonthsInCircleMore', N'ru', N'Эти месяцы читают друг друга по кругу, и их числа продолжают меняться, поэтому они остаются устаревшими: {months}. Проверьте формулы и методологии, которые читают другие месяцы. {message}'),
    (N'jobs.recalcMonthsInCircleMore', N'kz', N'Бұл айлар бірін-бірі шеңбер бойынша оқиды және олардың сандары өзгере береді, сондықтан олар ескірген күйінде қалады: {months}. Басқа айларды оқитын формулалар мен әдістемелерді тексеріңіз. {message}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
