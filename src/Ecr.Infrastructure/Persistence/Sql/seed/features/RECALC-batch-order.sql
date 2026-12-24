-- RECALC:batch-order -- a document of a project recalculation waits for the documents it reads (RecalculationBatchRelease.WaitingKey)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'jobs.recalcWaitsForSources', N'en', N'Waits for the documents it takes numbers from. Starts by itself as soon as they are calculated; you need to do nothing.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.recalcWaitsForSources', N'ru', N'Ждёт документы, из которых берёт числа. Начнётся сам, как только они будут пересчитаны; делать ничего не нужно.'),
    (N'jobs.recalcWaitsForSources', N'kz', N'Сандар алынатын құжаттарды күтуде. Олар есептелген бойда өзі басталады; ештеңе істеудің қажеті жоқ.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RECALC:batch-order -- end
