-- IMPORT:other-periods ── a workbook exported before the values of other months were noted in it ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'import.otherPeriodsNotCompared', N'en', N'This workbook was exported by an earlier version of the system. It changes cells of other periods or cells shared by the whole year, and values that others have changed there since the export cannot be recognised. Compare the current values in the list, or export the document again and repeat your changes in the new workbook.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'import.otherPeriodsNotCompared', N'ru', N'Эта книга выгружена более ранней версией системы. Она меняет ячейки других периодов или общие ячейки года, и распознать значения, которые другие изменили там после выгрузки, нельзя. Сверьте текущие значения в списке или выгрузите документ заново и повторите изменения в новой книге.'),
    (N'import.otherPeriodsNotCompared', N'kz', N'Бұл кітап жүйенің бұрынғы нұсқасымен экспортталған. Ол басқа кезеңдердің ұяшықтарын немесе жылға ортақ ұяшықтарды өзгертеді, ал экспорттан кейін басқалар сол жерде өзгерткен мәндерді анықтау мүмкін емес. Тізімдегі ағымдағы мәндерді салыстырыңыз немесе құжатты қайта экспорттап, өзгерістерді жаңа кітапта қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- IMPORT:other-periods ── end ──
