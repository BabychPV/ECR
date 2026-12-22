-- COLL:approved-month-waits ── a value of a source that waits for the return of a submitted or approved month (`CoverageDetails.ApprovedMonth`) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'coverageEvents.approvedMonth', N'ru', N'Ячейка {cell}: новое значение {value} из источника не записано, в ячейке осталось прежнее. Её показывает поданный или утверждённый месяц ({months}). Чтобы принять новое значение, верните этот месяц в работу: оно запишется при следующем сборе.'),
    (N'coverageEvents.approvedMonth', N'kz', N'{cell} ұяшығы: дереккөздегі жаңа мән {value} жазылмады, ұяшықта бұрынғысы қалды. Оны ұсынылған немесе бекітілген ай көрсетеді ({months}). Жаңа мәнді қабылдау үшін сол айды жұмысқа қайтарыңыз: ол келесі жинауда жазылады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'coverageEvents.approvedMonth', N'en', N'Cell {cell}: the new value {value} from the source was not written, the cell keeps the old one. A submitted or approved month shows it ({months}). To take the new value, return that month to work: it is written with the next collection.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:approved-month-waits ── end of section ──
