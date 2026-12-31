-- fx-paging-review: actions and numbers over rows of a long table that are not loaded yet
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.status.loadedOnly', N'en', N'Of the loaded rows only. Select whole columns to see the numbers of all rows.', 1),
    (N'grid.cellColor.tooLarge', N'en', N'Nothing was coloured: {count} cells are selected, and at most {max} can be coloured at once. Select fewer rows or columns and colour them in parts.', 1),
    (N'grid.cellColor.rowsNotRead', N'en', N'Nothing was coloured: some of the selected rows could not be loaded, or the table changed meanwhile. Check the connection and choose the colour again.', 1),
    (N'rowLock.tooManyRows', N'en', N'{count} rows are selected, and at most {max} can be locked at once. Select fewer rows and lock them in parts.', 1),
    (N'rowLock.rowsNotRead', N'en', N'Nothing was locked: some of the selected rows could not be loaded, or the table changed meanwhile. Check the connection and press the button again.', 1),
    (N'inspector.issues.link.firstListed', N'en', N'The first {listed} of {count} {count|row|rows} {listed|is|are} listed. Correct them, and the next ones appear here.', 1),
    (N'inspector.issues.link.unread', N'en', N'Not all rows were checked for lost references', 1),
    (N'inspector.issues.link.unreadWhy', N'en', N'The check of the whole table could not be loaded, so only the loaded rows were checked. Check the connection and refresh the page to try again.', 1),
    (N'grid.formulaOverride.restoreRows', N'en', N'Restore calculated values (rows: {count})', 1),
    (N'grid.formulaOverride.restoreTooManyRows', N'en', N'{count} rows are selected and not all of them are loaded. Manual values can be taken back in at most {max} such rows at once. Select fewer rows and do it in parts.', 1),
    (N'grid.formulaOverride.restoreRowsNotRead', N'en', N'Nothing was changed: some of the selected rows could not be loaded, or the table was changed or closed meanwhile. Check the connection and press the button again.', 1),
    (N'grid.formulaOverride.restoreNothing', N'en', N'There are no manual values in the selected rows and columns, so nothing was changed.', 1),
    (N'grid.formulaOverride.restoredPart', N'en', N'Manual values taken back: {done} of {count}. The others are in cells you cannot change now; point at such a cell to see why.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.status.loadedOnly', N'ru', N'Только по загруженным строкам. Выделите столбцы целиком, чтобы увидеть числа по всем строкам.'),
    (N'grid.status.loadedOnly', N'kz', N'Тек жүктелген жолдар бойынша. Барлық жолдың сандарын көру үшін бағандарды толық белгілеңіз.'),
    (N'grid.cellColor.tooLarge', N'ru', N'Ничего не окрашено: выделено ячеек {count}, а за один раз можно окрасить не больше {max}. Выделите меньше строк или столбцов и окрасьте по частям.'),
    (N'grid.cellColor.tooLarge', N'kz', N'Ештеңе боялмады: {count} ұяшық белгіленді, ал бір жолы ең көбі {max} бояуға болады. Азырақ жол немесе баған белгілеп, бөліп бояңыз.'),
    (N'grid.cellColor.rowsNotRead', N'ru', N'Ничего не окрашено: часть выделенных строк не загрузилась или таблица за это время изменилась. Проверьте соединение и выберите цвет ещё раз.'),
    (N'grid.cellColor.rowsNotRead', N'kz', N'Ештеңе боялмады: белгіленген жолдардың бір бөлігі жүктелмеді немесе кесте осы уақытта өзгерді. Байланысты тексеріп, түсті қайта таңдаңыз.'),
    (N'rowLock.tooManyRows', N'ru', N'Выделено строк: {count}, а за один раз можно заблокировать не больше {max}. Выделите меньше строк и заблокируйте по частям.'),
    (N'rowLock.tooManyRows', N'kz', N'Белгіленген жолдар: {count}, ал бір жолы ең көбі {max} бұғаттауға болады. Азырақ жол белгілеп, бөліп бұғаттаңыз.'),
    (N'rowLock.rowsNotRead', N'ru', N'Ничего не заблокировано: часть выделенных строк не загрузилась или таблица за это время изменилась. Проверьте соединение и нажмите кнопку ещё раз.'),
    (N'rowLock.rowsNotRead', N'kz', N'Ештеңе бұғатталмады: белгіленген жолдардың бір бөлігі жүктелмеді немесе кесте осы уақытта өзгерді. Байланысты тексеріп, түймені қайта басыңыз.'),
    (N'inspector.issues.link.firstListed', N'ru', N'Показаны первые {listed} из {count} {count|строки|строк}. Исправьте их, и здесь появятся следующие.'),
    (N'inspector.issues.link.firstListed', N'kz', N'{count} жолдың алғашқы {listed} көрсетілген. Оларды түзетсеңіз, мұнда келесілері шығады.'),
    (N'inspector.issues.link.unread', N'ru', N'Не все строки проверены на потерянные ссылки'),
    (N'inspector.issues.link.unread', N'kz', N'Жоғалған сілтемелерге барлық жол тексерілген жоқ'),
    (N'inspector.issues.link.unreadWhy', N'ru', N'Проверка всей таблицы не загрузилась, поэтому проверены только загруженные строки. Проверьте соединение и обновите страницу, чтобы повторить.'),
    (N'inspector.issues.link.unreadWhy', N'kz', N'Бүкіл кестені тексеру жүктелмеді, сондықтан тек жүктелген жолдар тексерілді. Байланысты тексеріп, қайталау үшін бетті жаңартыңыз.'),
    (N'grid.formulaOverride.restoreRows', N'ru', N'Вернуть вычисленные значения (строк: {count})'),
    (N'grid.formulaOverride.restoreRows', N'kz', N'Есептелген мәндерді қайтару (жолдар: {count})'),
    (N'grid.formulaOverride.restoreTooManyRows', N'ru', N'Выделено строк: {count}, и не все они загружены. За один раз ручные значения можно убрать не больше чем в {max} таких строках. Выделите меньше строк и сделайте это по частям.'),
    (N'grid.formulaOverride.restoreTooManyRows', N'kz', N'Белгіленген жолдар: {count}, және олардың бәрі жүктелмеген. Қолмен енгізілген мәндерді бір жолы ең көбі {max} осындай жолдан алып тастауға болады. Азырақ жол белгілеп, бөліп орындаңыз.'),
    (N'grid.formulaOverride.restoreRowsNotRead', N'ru', N'Ничего не изменено: часть выделенных строк не загрузилась либо таблица за это время изменилась или была закрыта. Проверьте соединение и нажмите кнопку ещё раз.'),
    (N'grid.formulaOverride.restoreRowsNotRead', N'kz', N'Ештеңе өзгермеді: белгіленген жолдардың бір бөлігі жүктелмеді немесе кесте осы уақытта өзгерді не жабылды. Байланысты тексеріп, түймені қайта басыңыз.'),
    (N'grid.formulaOverride.restoreNothing', N'ru', N'В выделенных строках и столбцах нет ручных значений, поэтому ничего не изменено.'),
    (N'grid.formulaOverride.restoreNothing', N'kz', N'Белгіленген жолдар мен бағандарда қолмен енгізілген мәндер жоқ, сондықтан ештеңе өзгермеді.'),
    (N'grid.formulaOverride.restoredPart', N'ru', N'Убрано ручных значений: {done} из {count}. Остальные стоят в ячейках, которые вам сейчас нельзя менять; наведите на такую ячейку, чтобы увидеть причину.'),
    (N'grid.formulaOverride.restoredPart', N'kz', N'Алынып тасталған қолмен енгізілген мәндер: {count} ішінен {done}. Қалғандары қазір сіз өзгерте алмайтын ұяшықтарда; себебін көру үшін сондай ұяшықтың үстіне меңзерді апарыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
