-- F389: the number beside "Documents" in the menu is gone, and its text with it.
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'nav.documents.staleCount', N'en', N'{count} need recalculation'),
    (N'nav.documents.staleCount', N'ru', N'{count} требуют пересчёта'),
    (N'nav.documents.staleCount', N'kz', N'{count} қайта есептеуді қажет етеді')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
