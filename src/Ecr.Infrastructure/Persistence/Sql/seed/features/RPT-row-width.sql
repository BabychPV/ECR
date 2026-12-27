-- RPT:row-width -- a table or a data set too wide for one row of SQL Server (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-RDS-0422.rowTooWide', N'ru', N'Выбранные колонки вместе не помещаются в одну строку, поэтому показать набор нельзя. Уберите часть колонок или разделите набор на два.'),
    (N'err.ECR-RDS-0422.rowTooWide', N'kz', N'Таңдалған бағандар бірге бір жолға сыймайды, сондықтан жиынтықты көрсету мүмкін емес. Бағандардың бір бөлігін алып тастаңыз немесе жиынтықты екіге бөліңіз.'),
    (N'health.reportviews.tooWide', N'ru', N'Представления отчётов созданы. Некоторые таблицы могут оказаться слишком широкими для отчёта, который берёт все их колонки сразу: {tables}. Если такой отчёт не строится, возьмите в один набор меньше колонок или разделите таблицу в шаблоне.'),
    (N'health.reportviews.tooWide', N'kz', N'Есеп көріністері құрылды. Кейбір кестелер барлық бағандарын бірден алатын есеп үшін тым кең болуы мүмкін: {tables}. Ондай есеп құрылмаса, бір жиынтыққа азырақ баған алыңыз немесе кестені үлгіде бөліңіз.'),
    (N'health.reportviews.namesLeftOut', N'ru', N'В некоторых широких представлениях отчётов не хватает места для всех колонок с названиями (ссылок, единиц, листов), и они не добавлены: {views}. Все числа и идентификаторы на месте. Чтобы получить название, присоедините rpt.v_RegistryEntryName или rpt.v_UnitName по идентификатору. Список недостающих названий - в первых строках каждого представления.'),
    (N'health.reportviews.namesLeftOut', N'kz', N'Кейбір кең есеп көріністерінде барлық атау бағандарына (сілтемелер, бірліктер, парақтар) орын жетпейді, сондықтан олар қосылмады: {views}. Барлық сандар мен идентификаторлар орнында. Атауды алу үшін rpt.v_RegistryEntryName немесе rpt.v_UnitName көрінісін идентификатор бойынша қосыңыз. Жетіспейтін атаулар тізімі әр көріністің алғашқы жолдарында.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-RDS-0422.rowTooWide', N'en', N'The chosen columns do not fit into one row together, so the data set cannot be shown. Remove some of the columns, or split the data set in two.', 1),
    (N'health.reportviews.tooWide', N'en', N'Report views are generated. Some tables may be too wide for a report that takes all their columns at once: {tables}. If such a report is refused, take fewer columns into one data set, or split the table in the template.', 1),
    (N'health.reportviews.namesLeftOut', N'en', N'Some wide report views have no room for all name columns (names of links, units and sheets), so these are left out: {views}. All numbers and ids are there. To get a name, join rpt.v_RegistryEntryName or rpt.v_UnitName by the id. The first lines of each view list its missing names.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RPT:row-width -- end --
