-- DOCUX:issues-noted -- the heading over the lines of the Issues panel that no number counts (D-616) --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.noted', N'ru', N'К сведению, в число не входит'),
    (N'inspector.issues.noted', N'kz', N'Мәлімет үшін, санға кірмейді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.noted', N'en', N'For your information, not counted', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
