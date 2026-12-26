-- PROJECTS:month-columns ── F250: a project of quarters or of its own periods is not made with a template that has month columns ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.monthColumnsNeedMonths', N'en', N'Template {templateCode} (version {version}) has columns for single months, but the periods of the project are quarters or periods of its own. Nobody can say which of the months of such a period a month column takes, so the numbers could stand under the wrong month. Take a project of months, or a template without month columns.', 1),
    (N'projects.rollover.message.monthColumnsNeedMonths', N'en', N'No next-year project: template {templateCode} {version} has columns for single months, but the periods of the project are quarters or periods of its own, and nobody can say which of its months such a period would put into them. Create a project of months for the next year, or take a template without month columns.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.monthColumnsNeedMonths', N'ru', N'В шаблоне {templateCode} (версия {version}) есть столбцы отдельных месяцев, а периоды проекта — кварталы или собственные периоды. Нельзя сказать, какой из месяцев такого периода относится к месячному столбцу, поэтому числа могли бы оказаться не под своим месяцем. Возьмите проект с месячными периодами или шаблон без месячных столбцов.'),
    (N'err.ECR-TMPL-0422.monthColumnsNeedMonths', N'kz', N'{templateCode} үлгісінде ({version} нұсқасы) жеке айлардың бағандары бар, ал жобаның кезеңдері — тоқсандар немесе жобаның өз кезеңдері. Мұндай кезеңнің қай айы айлық бағанға жататынын айту мүмкін емес, сондықтан сандар басқа айдың астында тұруы мүмкін. Кезеңдері айлық жобаны немесе айлық бағандары жоқ үлгіні алыңыз.'),
    (N'projects.rollover.message.monthColumnsNeedMonths', N'ru', N'Проект следующего года не создан: в шаблоне {templateCode} {version} есть столбцы отдельных месяцев, а периоды проекта — кварталы или собственные периоды, и нельзя сказать, какой из месяцев такого периода относится к месячному столбцу. Создайте на следующий год проект с месячными периодами или возьмите шаблон без месячных столбцов.'),
    (N'projects.rollover.message.monthColumnsNeedMonths', N'kz', N'Келесі жылдың жобасы құрылмады: {templateCode} {version} үлгісінде жеке айлардың бағандары бар, ал жобаның кезеңдері — тоқсандар немесе жобаның өз кезеңдері, сондықтан мұндай кезеңнің қай айы айлық бағанға жататынын айту мүмкін емес. Келесі жылға кезеңдері айлық жоба құрыңыз немесе айлық бағандары жоқ үлгіні алыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:month-columns ── кінець секції ──
