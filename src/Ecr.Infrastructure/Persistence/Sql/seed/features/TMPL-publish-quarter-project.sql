-- TMPL:publish-quarter-project -- (F250: a draft with month columns is not published while a project of quarters or of its own periods uses it)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.projectWithoutMonths', N'en', N'This version has columns for single months, but project {projectCode} already uses it, and its periods are quarters or periods of its own. Nobody can say which month of such a period a month column takes. Remove the month columns from this draft, or add them in the next version of the template, which this project does not take.', 1),
    (N'err.ECR-TMPL-0422.projectWithoutMonthsUnnamed', N'en', N'This version has columns for single months, but a project you have no access to already uses it, and its periods are quarters or periods of its own. Nobody can say which month of such a period a month column takes. Remove the month columns from this draft, or ask an administrator which project it is.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.projectWithoutMonths', N'ru', N'В этой версии есть столбцы отдельных месяцев, но её уже использует проект {projectCode}, периоды которого — кварталы или собственные периоды. Нельзя сказать, какой из месяцев такого периода относится к месячному столбцу. Уберите месячные столбцы из этого черновика или добавьте их в следующей версии шаблона, на которую этот проект не переходит.'),
    (N'err.ECR-TMPL-0422.projectWithoutMonths', N'kz', N'Бұл нұсқада жеке айлардың бағандары бар, бірақ оны {projectCode} жобасы қолданып отыр, ал оның кезеңдері — тоқсандар немесе жобаның өз кезеңдері. Мұндай кезеңнің қай айы айлық бағанға жататынын айту мүмкін емес. Айлық бағандарды осы нобайдан алып тастаңыз немесе оларды үлгінің осы жоба көшпейтін келесі нұсқасында қосыңыз.'),
    (N'err.ECR-TMPL-0422.projectWithoutMonthsUnnamed', N'ru', N'В этой версии есть столбцы отдельных месяцев, но её уже использует проект, к которому у вас нет доступа, и его периоды — кварталы или собственные периоды. Нельзя сказать, какой из месяцев такого периода относится к месячному столбцу. Уберите месячные столбцы из этого черновика или спросите администратора, какой это проект.'),
    (N'err.ECR-TMPL-0422.projectWithoutMonthsUnnamed', N'kz', N'Бұл нұсқада жеке айлардың бағандары бар, бірақ оны сізге қолжетімсіз жоба қолданып отыр, ал оның кезеңдері — тоқсандар немесе жобаның өз кезеңдері. Мұндай кезеңнің қай айы айлық бағанға жататынын айту мүмкін емес. Айлық бағандарды осы нобайдан алып тастаңыз немесе әкімшіден бұл қай жоба екенін сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- TMPL:publish-quarter-project -- end --
