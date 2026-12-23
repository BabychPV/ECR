-- fx-enter-type-lost: keys for a field that was not drawn in time; an edit that met a sheet closed meanwhile.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.typedLate', N'en', N'Something you typed was not entered: the cell was not ready for it. Please check the value and type it again.', 1),
    (N'grid.editTurnedReadOnly', N'en', N'Your last change was not saved: this sheet can no longer be edited (submitted, approved or closed). The saved value stays.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.typedLate', N'ru', N'Часть набранного не введена: ячейка была ещё не готова. Проверьте значение и наберите ещё раз.'),
    (N'grid.typedLate', N'kz', N'Терілгеннің бір бөлігі енгізілмеді: ұяшық әлі дайын емес еді. Мәнді тексеріп, қайта теріңіз.'),
    (N'grid.editTurnedReadOnly', N'ru', N'Последнее изменение не сохранено: этот лист больше нельзя править (подан, утверждён или закрыт). Осталось сохранённое значение.'),
    (N'grid.editTurnedReadOnly', N'kz', N'Соңғы өзгеріс сақталмады: бұл парақты енді өңдеуге болмайды (жіберілген, бекітілген немесе жабылған). Сақталған мән қалды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
