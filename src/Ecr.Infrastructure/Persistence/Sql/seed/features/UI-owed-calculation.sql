-- UI:owed-calculation: a calculation the month waits for, without a job to name (F199)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'calcStatus.owed', N'en', N'A calculation is still to come', 1),
    (N'calcStatus.owedHint', N'en', N'This period still has to be calculated after a saved change, a published methodology or a change of a source document, so its numbers may be old. Normally it starts by itself. Until then the period cannot be submitted or approved: Submit tells what it waits for and what to do.', 1),
    (N'grid.formulasReady.owed', N'en', N'Formulas ready; a calculation of this period is still to come: see the calculation state at the top of the page', 1)
  ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'calcStatus.owed', N'ru', N'Расчёт ещё предстоит'),
    (N'calcStatus.owed', N'kz', N'Есептеу әлі алда'),
    (N'calcStatus.owedHint', N'ru', N'Период ещё нужно рассчитать после сохранённой правки, публикации методологии или изменения документа-источника, поэтому его числа могут быть устаревшими. Обычно расчёт начинается сам. До этого период нельзя подать или утвердить: при подаче система скажет, чего он ждёт и что сделать.'),
    (N'calcStatus.owedHint', N'kz', N'Сақталған түзетуден, әдістеме жарияланғаннан немесе дереккөз құжаты өзгергеннен кейін бұл кезеңді әлі есептеу керек, сондықтан оның сандары ескі болуы мүмкін. Әдетте есептеу өздігінен басталады. Оған дейін кезеңді тапсыруға немесе бекітуге болмайды: тапсыру кезінде жүйе оның нені күтіп тұрғанын және не істеу керегін айтады.'),
    (N'grid.formulasReady.owed', N'ru', N'Формулы готовы; расчёт этого периода ещё предстоит: смотрите состояние расчёта вверху страницы'),
    (N'grid.formulasReady.owed', N'kz', N'Формулалар дайын; бұл кезеңнің есептеуі әлі алда: беттің жоғарғы жағындағы есептеу күйін қараңыз')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
