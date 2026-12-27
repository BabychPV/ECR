-- COLL:approved-month-waits ── a value of a source that waits for the return of a submitted or approved month (`CoverageDetails.ApprovedMonth`) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'coverageEvents.doubleMapping', N'ru', N'В ячейку {cell} пишут несколько сопоставлений: {mappings}. Записано значение {used}, остальные не используются. Удалите или отключите лишнее сопоставление.'),
    (N'coverageEvents.doubleMapping', N'kz', N'{cell} ұяшығына бірнеше сәйкестендіру жазады: {mappings}. {used} мәні жазылды, қалғандары пайдаланылмайды. Артық сәйкестендіруді жойыңыз немесе өшіріңіз.'),
    (N'coverageEvents.approvedMonth', N'ru', N'Ячейка {cell}: новое значение {value} из источника не записано, в ячейке осталось прежнее. Её показывает поданный или утверждённый период ({months}). Чтобы принять новое значение, верните этот период в работу: система сразу запросит его снова. Если период закрыт, сначала его нужно открыть.'),
    (N'coverageEvents.approvedMonth', N'kz', N'{cell} ұяшығы: дереккөздегі жаңа мән {value} жазылмады, ұяшықта бұрынғысы қалды. Оны ұсынылған немесе бекітілген кезең көрсетеді ({months}). Жаңа мәнді қабылдау үшін сол кезеңді жұмысқа қайтарыңыз: жүйе оны бірден қайта сұрайды. Кезең жабық болса, алдымен оны ашу керек.'),
    (N'coverageEvents.keptManualCells', N'ru', N'Не записано собранных значений: {count}, потому что последним эти ячейки изменил человек, среди них {cells}. Введённые значения остаются. Чтобы снова брать значение из источника, очистите ячейку: её заполнит следующая загрузка.'),
    (N'coverageEvents.keptManualCells', N'kz', N'Жиналған мәндер жазылмады: {count}, себебі бұл ұяшықтарды соңғы болып адам өзгертті, олардың арасында {cells}. Енгізілген мәндер қалады. Мәнді қайтадан дереккөзден алу үшін ұяшықты тазалаңыз: оны келесі жүктеу толтырады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'coverageEvents.doubleMapping', N'en', N'Several mappings write cell {cell}: {mappings}. The value of {used} was written, the others are not used. Delete or switch off the extra mapping.', 1),
    (N'coverageEvents.approvedMonth', N'en', N'Cell {cell}: the new value {value} from the source was not written, the cell keeps the old one. A submitted or approved period shows it ({months}). To take the new value, return that period to work: the system asks for it again at once. If the period is closed, it has to be reopened first.', 1),
    (N'coverageEvents.keptManualCells', N'en', N'{count} collected values were not written, because a person changed these cells last, among them {cells}. The typed values stay. To take the value from the source again, clear the cell: the next load fills it.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:approved-month-waits ── end of section ──
