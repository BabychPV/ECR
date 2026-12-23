-- fx-click-right-after-enter, grid-total-mixed-units: characters dropped by a click right after Enter; Total of a column without a unit.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
FROM (VALUES
    (N'grid.typedBeforeClickLost', N'en', N'What you typed or pasted just before the click was not carried out: the table had not reached that cell yet. Please repeat it.', 1),
    (N'grid.totalsNoUnitHint', N'en', N'This column has no unit: the rows may have different ones.', 1)
) AS v([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
FROM (VALUES
    (N'grid.typedBeforeClickLost', N'ru', N'Набранное или вставленное прямо перед щелчком не выполнено: таблица ещё не дошла до той ячейки. Повторите, пожалуйста.'),
    (N'grid.typedBeforeClickLost', N'kz', N'Басар алдында терілген немесе қойылған мән орындалмады: кесте ол ұяшыққа әлі жетпеген еді. Қайталаңыз.'),
    (N'grid.totalsNoUnitHint', N'ru', N'У этого столбца нет единицы измерения: у строк они могут быть разными.'),
    (N'grid.totalsNoUnitHint', N'kz', N'Бұл бағанның өлшем бірлігі жоқ: жолдардың бірліктері әртүрлі болуы мүмкін.')
) AS v([Key], Lang, Val)
OPTION (RECOMPILE);
GO
