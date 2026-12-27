-- UI:submit-waits-for: Submit waits with the sentence of the line above the table (F80). {what} is that sentence.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.notices.submitWaitsFor', N'en', N'{what} — the sheet can be submitted or approved as soon as this ends (usually within a minute)', 1)
  ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.notices.submitWaitsFor', N'ru', N'{what} — лист можно будет подать или утвердить сразу после окончания (обычно в течение минуты)'),
    (N'document.notices.submitWaitsFor', N'kz', N'{what} — аяқталған соң парақты бірден тапсыруға немесе бекітуге болады (әдетте бір минут ішінде)')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'document.notices.submitWaitsOtherMonths', N'en', N'Other periods of the document are still being recalculated — the sheet can be submitted or approved as soon as they finish (usually within a minute)'),
    (N'document.notices.submitWaitsOtherMonths', N'ru', N'Другие периоды документа ещё пересчитываются — лист можно будет подать или утвердить сразу после окончания (обычно в течение минуты)'),
    (N'document.notices.submitWaitsOtherMonths', N'kz', N'Құжаттың басқа кезеңдері әлі қайта есептелуде — аяқталған соң парақты бірден тапсыруға немесе бекітуге болады (әдетте бір минут ішінде)')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
