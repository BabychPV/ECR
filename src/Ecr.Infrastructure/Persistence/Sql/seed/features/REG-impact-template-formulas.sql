-- REG:impact-template-formulas ── ru/kz: a document of the impact list that reads the registry by a template formula; en - below ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'registries.impact.viaTemplate', N'ru', N'Формулы шаблона {template}'),
    (N'registries.impact.viaTemplate', N'kz', N'{template} үлгісінің формулалары')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- REG:impact-template-formulas ── кінець секції ──
-- REG:impact-template-formulas ── en; ru/kz - above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'registries.impact.viaTemplate', N'en', N'Formulas of template {template}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- REG:impact-template-formulas ── кінець секції ──
-- REG:impact-template-formulas ── changed texts (REG-rt25-client.sql): the list is no longer about methodologies only ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'registries.impact.hint', N'ru', N'Документы открытых периодов, результаты которых посчитаны методикой, читающей этот справочник. Закрытые периоды не пересчитываются и не показываются.',
     N'Документы, числа которых посчитаны методикой или формулой шаблона, читающей этот справочник. Месяцы, закрытые для ввода, показываются, пока проект ещё можно пересчитать.'),
    (N'registries.impact.hint', N'ru', N'Документы, результаты которых посчитаны методикой, читающей этот справочник. Месяцы, закрытые для ввода, показываются, пока проект ещё можно пересчитать.',
     N'Документы, числа которых посчитаны методикой или формулой шаблона, читающей этот справочник. Месяцы, закрытые для ввода, показываются, пока проект ещё можно пересчитать.'),
    (N'registries.impact.hint', N'kz', N'Нәтижелері осы анықтамалықты оқитын әдістемемен есептелген ашық кезеңдердің құжаттары. Жабық кезеңдер қайта есептелмейді және көрсетілмейді.',
     N'Сандары осы анықтамалықты оқитын әдістемемен немесе үлгі формуласымен есептелген құжаттар. Енгізуге жабық айлар жобаны қайта есептеуге болатын кезде көрсетіледі.'),
    (N'registries.impact.hint', N'kz', N'Нәтижелері осы анықтамалықты оқитын әдістемемен есептелген құжаттар. Енгізуге жабық айлар жобаны қайта есептеуге болатын кезде көрсетіледі.',
     N'Сандары осы анықтамалықты оқитын әдістемемен немесе үлгі формуласымен есептелген құжаттар. Енгізуге жабық айлар жобаны қайта есептеуге болатын кезде көрсетіледі.'),
    (N'registries.impact.hint', N'en', N'Documents in open periods whose results were calculated by a methodology that reads this registry. Closed periods are never recalculated and are not listed.',
     N'Documents whose numbers were calculated by a methodology or a template formula that reads this registry. Months closed for input are listed while the project can still be recalculated.'),
    (N'registries.impact.hint', N'en', N'Documents whose results were calculated by a methodology that reads this registry. Months closed for input are listed while the project can still be recalculated.',
     N'Documents whose numbers were calculated by a methodology or a template formula that reads this registry. Months closed for input are listed while the project can still be recalculated.'),
    (N'registries.impact.via', N'ru', N'Методики',
     N'Через что'),
    (N'registries.impact.via', N'kz', N'Әдістемелер',
     N'Не арқылы'),
    (N'registries.impact.via', N'en', N'Methodologies',
     N'Read by'),
    (N'calculation.staleRegistry', N'ru', N'Справочник "{name}" изменён после расчёта',
     N'Справочник "{name}" изменён после расчёта. Чтобы учесть новые значения, пересчитайте месяц (закрытый месяц сначала откройте повторно)'),
    (N'calculation.staleRegistry', N'kz', N'"{name}" анықтамалығы есептеуден кейін өзгертілді',
     N'"{name}" анықтамалығы есептеуден кейін өзгертілді. Жаңа мәндерді ескеру үшін айды қайта есептеңіз (жабық айды алдымен қайта ашыңыз)'),
    (N'calculation.staleRegistry', N'en', N'Registry "{name}" was changed after the calculation',
     N'Registry "{name}" was changed after the calculation. To use the new values, recalculate the month (reopen a closed month first)')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- REG:impact-template-formulas ── кінець секції ──
