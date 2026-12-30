-- F385: the text stands after a number ("2 needs a new check"), so it does not agree with it any more.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issuesNeedCheck', N'en', N'needs a new check', N'new check needed')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
