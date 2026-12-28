-- UXT:tester-22 -- names of units, report views without names, parts of the dataset page on their way (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.reportviews.namesOmitted', N'ru', N'В некоторых широких представлениях отчётов нет колонок с названиями ссылок, единиц и листов, потому что в одной строке для них не хватает места; все числа и идентификаторы на месте.'),
    (N'health.reportviews.namesOmitted', N'kz', N'Кейбір кең есеп көріністерінде сілтемелердің, бірліктердің және парақтардың атау бағандары жоқ, өйткені бір жолда оларға орын жетпейді; барлық сандар мен идентификаторлар орнында.'),
    (N'units.codeInFormulas', N'ru', N'Код для формул'),
    (N'units.codeInFormulas', N'kz', N'Формулаларға арналған код'),
    (N'health.reportviews.withoutNames', N'ru', N'Представления без части названий: {count}'),
    (N'health.reportviews.withoutNames', N'kz', N'Атауларының бір бөлігі жоқ көріністер: {count}'),
    (N'health.reportviews.namesMissing', N'ru', N'не добавлено колонок с названиями: {count}'),
    (N'health.reportviews.namesMissing', N'kz', N'қосылмаған атау бағандары: {count}'),
    (N'health.reportviews.showAll', N'ru', N'Показать все: {count}'),
    (N'health.reportviews.showAll', N'kz', N'Барлығын көрсету: {count}'),
    (N'health.reportviews.showFew', N'ru', N'Показать меньше'),
    (N'health.reportviews.showFew', N'kz', N'Азырақ көрсету'),
    (N'health.reportviews.namesHow', N'ru', N'Чтобы получить название, присоедините rpt.v_RegistryEntryName или rpt.v_UnitName по идентификатору. Список недостающих названий - в первых строках каждого представления.'),
    (N'health.reportviews.namesHow', N'kz', N'Атауды алу үшін rpt.v_RegistryEntryName немесе rpt.v_UnitName көрінісін идентификатор бойынша қосыңыз. Жетіспейтін атаулар тізімі әр көріністің алғашқы жолдарында.'),
    (N'reportDatasets.matrix.rowsComing', N'ru', N'Показано колонок: {drawn} из {total}. Остальные загружаются.'),
    (N'reportDatasets.matrix.rowsComing', N'kz', N'Көрсетілген бағандар: {drawn} / {total}. Қалғандары жүктелуде.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.reportviews.namesOmitted', N'en', N'Some wide report views have no columns with the names of links, units and sheets, because one row has no room for them; all numbers and ids are there.', 1),
    (N'units.codeInFormulas', N'en', N'Code in formulas', 1),
    (N'health.reportviews.withoutNames', N'en', N'Views without some of the names: {count}', 1),
    (N'health.reportviews.namesMissing', N'en', N'name columns left out: {count}', 1),
    (N'health.reportviews.showAll', N'en', N'Show all {count}', 1),
    (N'health.reportviews.showFew', N'en', N'Show fewer', 1),
    (N'health.reportviews.namesHow', N'en', N'To get a name, join rpt.v_RegistryEntryName or rpt.v_UnitName by the id. The first lines of each view list its missing names.', 1),
    (N'reportDatasets.matrix.rowsComing', N'en', N'Columns shown: {drawn} of {total}. The rest are on their way.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'health.reportviews.namesLeftOut', N'en', N'Some wide report views have no room for all name columns (names of links, units and sheets), so these are left out: {views}. All numbers and ids are there. To get a name, join rpt.v_RegistryEntryName or rpt.v_UnitName by the id. The first lines of each view list its missing names.'),
    (N'health.reportviews.namesLeftOut', N'ru', N'В некоторых широких представлениях отчётов не хватает места для всех колонок с названиями (ссылок, единиц, листов), и они не добавлены: {views}. Все числа и идентификаторы на месте. Чтобы получить название, присоедините rpt.v_RegistryEntryName или rpt.v_UnitName по идентификатору. Список недостающих названий - в первых строках каждого представления.'),
    (N'health.reportviews.namesLeftOut', N'kz', N'Кейбір кең есеп көріністерінде барлық атау бағандарына (сілтемелер, бірліктер, парақтар) орын жетпейді, сондықтан олар қосылмады: {views}. Барлық сандар мен идентификаторлар орнында. Атауды алу үшін rpt.v_RegistryEntryName немесе rpt.v_UnitName көрінісін идентификатор бойынша қосыңыз. Жетіспейтін атаулар тізімі әр көріністің алғашқы жолдарында.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- UXT:tester-22 -- end --
