-- RECALC:closed-month-mark -- "recalculated after input closed" says what happened: a number of the closed month, or only figures of the year kept in it.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'sheet.inputClosedMonth', N'en', N'{month}: recalculated after input closed', 1),
    (N'sheet.inputClosedYearTotal', N'en', N'Figures for the year changed by {cause}', 1),
    (N'sheet.inputClosedYearTotalHint', N'en', N'figures for the whole year, such as its total, are kept in {month}, which is closed for input. The numbers of this month itself did not change.', 1),
    (N'sheet.inputClosedYearTotalOther', N'en', N'Figures for the year changed after input closed', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'sheet.inputClosedMonth', N'ru', N'{month}: пересчитано после закрытия ввода'),
    (N'sheet.inputClosedMonth', N'kz', N'{month}: жабылғаннан кейін қайта есептелді'),
    (N'sheet.inputClosedYearTotal', N'ru', N'Данные за год изменил {cause}'),
    (N'sheet.inputClosedYearTotal', N'kz', N'Жыл деректерін өзгерткен кезең: {cause}'),
    (N'sheet.inputClosedYearTotalHint', N'ru', N'данные за весь год, например итог, хранятся в месяце, закрытом для ввода: {month}. Числа самого этого месяца не изменились.'),
    (N'sheet.inputClosedYearTotalHint', N'kz', N'бүкіл жылдың деректері, мысалы қорытындысы, енгізу жабылған айда сақталады: {month}. Осы айдың өз сандары өзгерген жоқ.'),
    (N'sheet.inputClosedYearTotalOther', N'ru', N'Данные за год изменились после закрытия ввода'),
    (N'sheet.inputClosedYearTotalOther', N'kz', N'Жыл деректері енгізу жабылғаннан кейін өзгерді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
