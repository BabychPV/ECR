-- COLL:approved-month-waits ── a value of a source that waits for the return of a submitted or approved month (`CoverageDetails.ApprovedMonth`) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'coverageEvents.doubleMapping', N'ru', N'В ячейку {cell} пишут несколько сопоставлений: {mappings}. Записано значение {used}, остальные не используются. Удалите или отключите лишнее сопоставление.'),
    (N'coverageEvents.doubleMapping', N'kz', N'{cell} ұяшығына бірнеше сәйкестендіру жазады: {mappings}. {used} мәні жазылды, қалғандары пайдаланылмайды. Артық сәйкестендіруді жойыңыз немесе өшіріңіз.'),
    (N'coverageEvents.approvedMonth', N'ru', N'Ячейка {cell}: новое значение {value} из источника не записано, в ячейке осталось прежнее. Её показывает поданный или утверждённый месяц ({months}). Чтобы принять новое значение, верните этот месяц в работу: система сразу запросит его снова. Если месяц закрыт, сначала его нужно открыть.'),
    (N'coverageEvents.approvedMonth', N'kz', N'{cell} ұяшығы: дереккөздегі жаңа мән {value} жазылмады, ұяшықта бұрынғысы қалды. Оны ұсынылған немесе бекітілген ай көрсетеді ({months}). Жаңа мәнді қабылдау үшін сол айды жұмысқа қайтарыңыз: жүйе оны бірден қайта сұрайды. Ай жабық болса, алдымен оны ашу керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'coverageEvents.doubleMapping', N'en', N'Several mappings write cell {cell}: {mappings}. The value of {used} was written, the others are not used. Delete or switch off the extra mapping.', 1),
    (N'coverageEvents.approvedMonth', N'en', N'Cell {cell}: the new value {value} from the source was not written, the cell keeps the old one. A submitted or approved month shows it ({months}). To take the new value, return that month to work: the system asks for it again at once. If the month is closed, it has to be reopened first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:approved-month-waits ── end of section ──
