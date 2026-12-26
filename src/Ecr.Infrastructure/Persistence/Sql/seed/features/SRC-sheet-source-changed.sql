-- SRC:sheet-source-changed ── a source changed after ONE sheet of an open month was approved: the item names that sheet and what to do with
-- it; "this month was approved, reopen the month" would be wrong there ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.calc.sourceChangedSheet.problem', N'en', N'The source data for {months} changed after approval. Approved with the earlier data: {sheets}', 1),
    (N'inspector.issues.calc.sourceChangedSheet.why', N'en', N'An approved sheet is not recalculated, so its numbers may be outdated. Reopen each named sheet, recalculate it and submit it for approval again.', 1),
    (N'document.calcIssues.source.changedSheet.title', N'en', N'The source data for {months} changed after approval. Approved with the earlier data: {sheets}', 1),
    (N'document.calcIssues.source.changedSheet.hint', N'en', N'An approved sheet is not recalculated automatically. Review its numbers; to apply the source data, reopen the sheet and recalculate it, or ask an administrator to recalculate the dependent documents including approved ones.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ⚠ kz: a working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.calc.sourceChangedSheet.problem', N'ru', N'Исходные данные за {months} изменились после утверждения. По прежним данным утверждено: {sheets}'),
    (N'inspector.issues.calc.sourceChangedSheet.problem', N'kz', N'{months} үшін бастапқы деректер бекітуден кейін өзгерді. Бұрынғы деректермен бекітілген: {sheets}'),
    (N'inspector.issues.calc.sourceChangedSheet.why', N'ru', N'Утверждённый лист не пересчитывается, поэтому его показатели могли устареть. Верните каждый названный лист в работу, пересчитайте его и снова подайте на утверждение.'),
    (N'inspector.issues.calc.sourceChangedSheet.why', N'kz', N'Бекітілген парақ қайта есептелмейді, сондықтан оның көрсеткіштері ескіруі мүмкін. Аталған әр парақты жұмысқа қайтарып, қайта есептеңіз және бекітуге қайта тапсырыңыз.'),
    (N'document.calcIssues.source.changedSheet.title', N'ru', N'Исходные данные за {months} изменились после утверждения. По прежним данным утверждено: {sheets}'),
    (N'document.calcIssues.source.changedSheet.title', N'kz', N'{months} үшін бастапқы деректер бекітуден кейін өзгерді. Бұрынғы деректермен бекітілген: {sheets}'),
    (N'document.calcIssues.source.changedSheet.hint', N'ru', N'Утверждённый лист автоматически не пересчитывается. Проверьте его числа; чтобы применить данные источника, верните лист в работу и пересчитайте его или попросите администратора пересчитать зависимые документы вместе с утверждёнными.'),
    (N'document.calcIssues.source.changedSheet.hint', N'kz', N'Бекітілген парақ автоматты түрде қайта есептелмейді. Оның сандарын тексеріңіз; дереккөз деректерін қолдану үшін парақты жұмысқа қайтарып, қайта есептеңіз немесе әкімшіден тәуелді құжаттарды бекітілгендерімен бірге қайта есептеуді сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- The mark of the document list covers such months too: "approved months" becomes "approved sheets".
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.sourceChangedHint', N'en', N'The source document changed after approval: {months}. Approved months are not recalculated automatically — review them; reopen and recalculate, or recalculate the dependents including approved ones.', N'The source document changed after approval: {months}. Approved sheets are not recalculated automatically — review them; reopen and recalculate, or recalculate the dependents including approved ones.'),
    (N'documents.sourceChangedHint', N'ru', N'Документ-источник изменился после утверждения: {months}. Утверждённые месяцы автоматически не пересчитываются — проверьте их; верните в работу и пересчитайте или пересчитайте зависимые вместе с утверждёнными.', N'Документ-источник изменился после утверждения: {months}. Утверждённые листы автоматически не пересчитываются — проверьте их; верните в работу и пересчитайте или пересчитайте зависимые вместе с утверждёнными.'),
    (N'documents.sourceChangedHint', N'kz', N'Бастапқы құжат бекітуден кейін өзгерді: {months}. Бекітілген айлар автоматты түрде қайта есептелмейді — оларды тексеріңіз; жұмысқа қайтарып қайта есептеңіз немесе тәуелділерді бекітілгендерімен бірге қайта есептеңіз.', N'Бастапқы құжат бекітуден кейін өзгерді: {months}. Бекітілген парақтар автоматты түрде қайта есептелмейді — оларды тексеріңіз; жұмысқа қайтарып қайта есептеңіз немесе тәуелділерді бекітілгендерімен бірге қайта есептеңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- SRC:sheet-source-changed ── end ──
