-- fx-head-preview-raw-codes: a name the server does not give; a person never sees an identifier. (Rows still loading: UI-grid-paging.sql.)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.nameUnknown', N'en', N'Name not available', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.nameUnknown', N'ru', N'Название недоступно'),
    (N'grid.nameUnknown', N'kz', N'Атауы қолжетімсіз')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
