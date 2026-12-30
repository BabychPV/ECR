-- F385: the text stands after a number ("2 needs a new check"), so it does not agree with it any more.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issuesNeedCheck', N'en', N'needs a new check', N'new check needed')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- F385: the number counts errors and warnings, so the heading of its column says "issues" in every language (the en text already did).
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issues', N'ru', N'Ошибки', N'Замечания'),
    (N'documents.issues', N'kz', N'Қателер', N'Ескертулер')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- F385: "2 more in the document" read as two more; the words are short, so that the mark is one line of a card.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issuesMoreInDocument', N'en', N'more in the document', N'not all counted'),
    (N'documents.issuesMoreInDocument', N'ru', N'в документе есть ещё', N'это не все'),
    (N'documents.issuesMoreInDocument', N'kz', N'құжатта тағы бар', N'бәрі емес'),
    (N'documents.issuesNeedCheck', N'ru', N'нужна новая проверка', N'проверьте'),
    (N'documents.issuesNeedCheck', N'kz', N'қайта тексеру керек', N'тексеріңіз')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- F385: a mark on a card has no heading above it, so it names itself.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.issuesLabel', N'ru', N'Замечания:'),
    (N'documents.issuesLabel', N'kz', N'Ескертулер:'),
    (N'documents.board.issuesHidden', N'ru', N'Замечания: число скрыто'),
    (N'documents.board.issuesHidden', N'kz', N'Ескертулер: саны жасырылған'),
    (N'documents.board.issuesNotChecked', N'ru', N'Замечания: ещё не проверялись'),
    (N'documents.board.issuesNotChecked', N'kz', N'Ескертулер: әлі тексерілмеген')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.issuesLabel', N'en', N'Issues:', 1),
    (N'documents.board.issuesHidden', N'en', N'Issues: number hidden', 1),
    (N'documents.board.issuesNotChecked', N'en', N'Issues: not checked yet', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
