-- CONS:archive-part-of-year ── ru/kz: the nightly check names a year that is only partly in the archive (F329) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'consistency.rule.ARCHIVE_PART_OF_YEAR', N'ru', N'Год в архиве только частично'),
    (N'consistency.finding.ARCHIVE_PART_OF_YEAR', N'ru', N'Год {year} в архиве только частично: периоды {archived} там, {live} нет. В отчётах за год могут отсутствовать значения, а ночной перенос этот год не трогает. Администратор базы данных исправляет это одним вызовом: {call}'),
    (N'consistency.rule.ARCHIVE_PART_OF_YEAR', N'kz', N'Жыл мұрағатта тек ішінара'),
    (N'consistency.finding.ARCHIVE_PART_OF_YEAR', N'kz', N'{year} жылы мұрағатта тек ішінара: {archived} кезеңдері сонда, {live} кезеңдері онда емес. Жылдық есептерде мәндер жетіспеуі мүмкін, ал түнгі көшіру бұл жылға тимейді. Дерекқор әкімшісі мұны бір шақырумен түзетеді: {call}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CONS:archive-part-of-year ── кінець секції ──

-- CONS:archive-part-of-year ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'consistency.rule.ARCHIVE_PART_OF_YEAR', N'en', N'Year only partly in the archive', 1),
    (N'consistency.finding.ARCHIVE_PART_OF_YEAR', N'en', N'Year {year} is only partly in the archive: the periods {archived} are there, {live} are not. Reports of the year may lack values, and the nightly transfer leaves this year alone. A database administrator puts it right with one call: {call}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CONS:archive-part-of-year ── кінець секції ──
