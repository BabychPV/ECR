-- fx-paste-right-after-enter: a paste right after Enter in the last row (or Tab in the last column) has no cell to go to.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.pasteNowhere', N'en', N'Nothing was pasted: there is no next cell here, and what you have just typed stays. Select a cell and paste again.', 1),
    (N'grid.pasteOnTotals', N'en', N'Nothing was pasted: the total row is calculated from the rows above. Select a cell of the table and paste again.', 1),
    (N'grid.pasteNotHere', N'en', N'Nothing was pasted: this field takes no text from the clipboard. Type the value or choose it.', 1),
    (N'grid.pasteTableClosed', N'en', N'Nothing was pasted: the table was closed first. Open it and paste again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.pasteNowhere', N'ru', N'Ничего не вставлено: следующей ячейки здесь нет, а только что введённое сохранено. Выберите ячейку и вставьте ещё раз.'),
    (N'grid.pasteOnTotals', N'ru', N'Ничего не вставлено: строка итогов считается из строк выше. Выберите ячейку таблицы и вставьте ещё раз.'),
    (N'grid.pasteOnTotals', N'kz', N'Ештеңе қойылмады: қорытынды жол жоғарыдағы жолдардан есептеледі. Кестенің ұяшығын таңдап, қайта қойыңыз.'),
    (N'grid.pasteNotHere', N'ru', N'Ничего не вставлено: это поле не принимает текст из буфера. Введите значение или выберите его.'),
    (N'grid.pasteNotHere', N'kz', N'Ештеңе қойылмады: бұл өріс буферден мәтін қабылдамайды. Мәнді теріңіз немесе таңдаңыз.'),
    (N'grid.pasteTableClosed', N'ru', N'Ничего не вставлено: таблицу закрыли раньше. Откройте её и вставьте ещё раз.'),
    (N'grid.pasteTableClosed', N'kz', N'Ештеңе қойылмады: кесте бұрын жабылды. Оны ашып, қайта қойыңыз.'),
    (N'grid.pasteNowhere', N'kz', N'Ештеңе қойылмады: мұнда келесі ұяшық жоқ, ал жаңа ғана терілген мән сақталды. Ұяшықты таңдап, қайта қойыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
