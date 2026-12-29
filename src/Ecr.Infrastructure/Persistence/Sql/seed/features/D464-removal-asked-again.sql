-- F373: why a removal of missing events that was confirmed is asked again. kz - a working translation, for the terminologist to check.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'sourceEvents.removalChanged', N'ru', N'После вашего подтверждения события изменились, поэтому удаление нужно подтвердить ещё раз.'),
    (N'sourceEvents.removalChanged', N'kz', N'Сіз растағаннан кейін оқиғалар өзгерді, сондықтан жоюды қайта растау керек.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'sourceEvents.removalChanged', N'en', N'The events have changed since the removal was confirmed, so it has to be confirmed again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
