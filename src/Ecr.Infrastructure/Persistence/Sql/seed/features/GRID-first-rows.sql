-- fx-head-preview-raw-codes: the first rows of a table that is still loading, and a name the server does not give; a person never sees an identifier.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.firstRows', N'en', N'Loading the table: the first {shown} of {total} rows, for viewing only. Editing and filters start when all rows are here.', 1),
    (N'grid.firstRowsWait', N'en', N'Not yet: the table is still loading. Editing, copying, sorting and filters start when all rows are here.', 1),
    (N'grid.nameUnknown', N'en', N'Name not available', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.firstRows', N'ru', N'Таблица загружается: первые строки ({shown} из {total}), пока только просмотр. Правка и фильтры заработают, когда загрузятся все строки.'),
    (N'grid.firstRows', N'kz', N'Кесте жүктелуде: алғашқы жолдар ({total} ішінен {shown}), әзірге тек қарау. Өңдеу мен сүзгілер барлық жол жүктелгенде іске қосылады.'),
    (N'grid.firstRowsWait', N'ru', N'Пока нельзя: таблица ещё загружается. Правка, копирование, сортировка и фильтры заработают, когда загрузятся все строки.'),
    (N'grid.firstRowsWait', N'kz', N'Әзірге болмайды: кесте әлі жүктелуде. Өңдеу, көшіру, сұрыптау және сүзгілер барлық жол жүктелгенде іске қосылады.'),
    (N'grid.nameUnknown', N'ru', N'Название недоступно'),
    (N'grid.nameUnknown', N'kz', N'Атауы қолжетімсіз')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
