-- PROJECTS:month-columns ── F250: a project of quarters or of its own periods is not made with a template that has month columns ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.monthColumnsNeedMonths', N'en', N'Template {templateCode} (version {version}) has columns for single months, but the periods of the project are quarters or periods of its own. Nobody can say which of the months of such a period a month column takes, so the numbers could stand under the wrong month. Take a project of months, or a template without month columns.', 1),
    (N'err.ECR-TMPL-0422.moveBringsMonthColumns', N'en', N'The documents cannot move to version {version} of template {templateCode}: it has columns for single months and the present version has none, but the periods of the project are quarters or periods of its own. Nobody can say which of the months of such a period a month column takes, so the numbers could stand under the wrong month. Stay on the present version, or take a version without month columns.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.monthColumnsNeedMonths', N'ru', N'В шаблоне {templateCode} (версия {version}) есть столбцы отдельных месяцев, а периоды проекта — кварталы или собственные периоды. Нельзя сказать, какой из месяцев такого периода относится к месячному столбцу, поэтому числа могли бы оказаться не под своим месяцем. Возьмите проект с месячными периодами или шаблон без месячных столбцов.'),
    (N'err.ECR-TMPL-0422.monthColumnsNeedMonths', N'kz', N'{templateCode} үлгісінде ({version} нұсқасы) жеке айлардың бағандары бар, ал жобаның кезеңдері — тоқсандар немесе жобаның өз кезеңдері. Мұндай кезеңнің қай айы айлық бағанға жататынын айту мүмкін емес, сондықтан сандар басқа айдың астында тұруы мүмкін. Кезеңдері айлық жобаны немесе айлық бағандары жоқ үлгіні алыңыз.'),
    (N'err.ECR-TMPL-0422.moveBringsMonthColumns', N'ru', N'Документы нельзя перенести на версию {version} шаблона {templateCode}: в ней есть столбцы отдельных месяцев, а в текущей версии их нет, при этом периоды проекта — кварталы или собственные периоды. Нельзя сказать, какой из месяцев такого периода относится к месячному столбцу, поэтому числа могли бы оказаться не под своим месяцем. Оставайтесь на текущей версии или возьмите версию без месячных столбцов.'),
    (N'err.ECR-TMPL-0422.moveBringsMonthColumns', N'kz', N'Құжаттарды {templateCode} үлгісінің {version} нұсқасына көшіруге болмайды: онда жеке айлардың бағандары бар, ал қазіргі нұсқада олар жоқ, жобаның кезеңдері — тоқсандар немесе жобаның өз кезеңдері. Мұндай кезеңнің қай айы айлық бағанға жататынын айту мүмкін емес, сондықтан сандар басқа айдың астында тұруы мүмкін. Қазіргі нұсқада қалыңыз немесе айлық бағандары жоқ нұсқаны алыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:month-columns ── кінець секції ──
