-- HELP:names-in-refusals -- ru/kz: refusals call a sheet by its name; a sheet the person may not see stays unnamed (kz to be checked)
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonthsHidden', N'ru', N'Строку нельзя удалить: её общие значения показывает лист, к которому у вас нет доступа, и его месяцы утверждены. Обратитесь к тому, кто утверждает этот документ.'),
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonthsHidden', N'kz', N'Бұл жолды жоюға болмайды: оның ортақ мәндерін сізге қолжетімсіз парақ көрсетеді және оның айлары бекітілген. Осы құжатты бекітетін адамға хабарласыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-ROW-0409.sharedValueOfApprovedMonthsHidden', N'en', N'This row cannot be deleted: a sheet you have no access to shows its shared values, and its months are approved. Ask the person who approves this document.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-DOC-0404.sheetNotInDocument', N'en', N'Sheet {sheetDefId} is not part of document {documentId}.', N'This sheet is not in the document, or you have no access to it. Reload the page.'),
    (N'err.ECR-DOC-0404.sheetNotInDocument', N'ru', N'Лист {sheetDefId} не входит в документ {documentId}.', N'Этого листа нет в документе, или у вас нет к нему доступа. Обновите страницу.'),
    (N'err.ECR-DOC-0404.sheetNotInDocument', N'kz', N'{sheetDefId} парағы {documentId} құжатына кірмейді.', N'Бұл парақ құжатта жоқ немесе оған қолжетімділігіңіз жоқ. Бетті жаңартыңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- HELP:names-in-refusals -- end --
