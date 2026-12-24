-- RPT:row-width -- a table or a data set too wide for one row of SQL Server (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-RDS-0422.rowTooWide', N'ru', N'Выбранные колонки вместе не помещаются в одну строку, поэтому показать набор нельзя. Уберите часть колонок или разделите набор на два.'),
    (N'err.ECR-RDS-0422.rowTooWide', N'kz', N'Таңдалған бағандар бірге бір жолға сыймайды, сондықтан жиынтықты көрсету мүмкін емес. Бағандардың бір бөлігін алып тастаңыз немесе жиынтықты екіге бөліңіз.'),
    (N'health.reportviews.tooWide', N'ru', N'Представления отчётов созданы. Некоторые таблицы могут оказаться слишком широкими для отчёта, который берёт все их колонки сразу: {tables}. Если такой отчёт не строится, возьмите в один набор меньше колонок или разделите таблицу в шаблоне.'),
    (N'health.reportviews.tooWide', N'kz', N'Есеп көріністері құрылды. Кейбір кестелер барлық бағандарын бірден алатын есеп үшін тым кең болуы мүмкін: {tables}. Ондай есеп құрылмаса, бір жиынтыққа азырақ баған алыңыз немесе кестені үлгіде бөліңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-RDS-0422.rowTooWide', N'en', N'The chosen columns do not fit into one row together, so the data set cannot be shown. Remove some of the columns, or split the data set in two.', 1),
    (N'health.reportviews.tooWide', N'en', N'Report views are generated. Some tables may be too wide for a report that takes all their columns at once: {tables}. If such a report is refused, take fewer columns into one data set, or split the table in the template.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RPT:row-width -- end --
