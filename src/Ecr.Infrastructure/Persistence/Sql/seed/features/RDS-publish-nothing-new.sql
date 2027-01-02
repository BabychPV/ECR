-- RDS:publish-nothing-new (F442): a draft that says what the revision in force says.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'reportDatasets.publish.nothing', N'en', N'The draft is the same as the published revision. There is nothing to publish.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'reportDatasets.publish.nothing', N'ru', N'Черновик совпадает с опубликованной редакцией. Публиковать нечего.'),
    (N'reportDatasets.publish.nothing', N'kz', N'Жоба жарияланған редакциямен бірдей. Жариялайтын ештеңе жоқ.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
