-- COLL:ui-grid-paging ── ru/kz: DESIGN-doc-server-paging §1 — строка большой таблицы, ещё не загруженная при прокрутке (серый заполнитель); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.pasteReadOnly', N'ru', N'Ничего не вставлено: пока загружались строки, лист закрыли для изменений (его отправили или закрыли период). Скопированные данные остались в буфере обмена: когда лист снова откроют для изменений, вставьте их ещё раз.'),
    (N'grid.pasteReadOnly', N'kz', N'Ештеңе кірістірілмеді: жолдар жүктеліп жатқанда парақ өзгерту үшін жабылды (ол жіберілді немесе кезең жабылды). Көшірілген деректер алмасу буферінде қалды: парақ өзгертуге қайта ашылғанда, оларды тағы бір рет кірістіріңіз.'),
    (N'grid.fillDownNotHere', N'ru', N'Ничего не изменено: Ctrl+D здесь не заполняет ячейки. Чтобы заполнить вниз, протяните маленький квадрат в углу выделения по загруженным строкам.'),
    (N'grid.fillDownNotHere', N'kz', N'Ештеңе өзгертілмеді: Ctrl+D мұнда ұяшықтарды толтырмайды. Төмен толтыру үшін таңдау бұрышындағы кішкентай шаршыны жүктелген жолдар бойымен сүйреңіз.'),
    (N'grid.copyLoading', N'ru', N'Загружаются строки для копирования… Нажмите Esc, чтобы остановить.'),
    (N'grid.copyLoading', N'kz', N'Көшіруге арналған жолдар жүктелуде… Тоқтату үшін Esc басыңыз.'),
    (N'grid.copyTotalsLoading', N'ru', N'Итоги ещё загружаются и будут скопированы, когда придут. Нажмите Esc, чтобы остановить.'),
    (N'grid.copyTotalsLoading', N'kz', N'Қорытындылар әлі жүктелуде, келгенде көшіріледі. Тоқтату үшін Esc басыңыз.'),
    (N'grid.copyDone', N'ru', N'Скопировано в буфер обмена. Строк: {count}.'),
    (N'grid.copyDone', N'kz', N'Алмасу буферіне көшірілді. Жолдар: {count}.'),
    (N'grid.copyNotRead', N'ru', N'Ничего не скопировано: данные для копирования не загрузились или таблица за это время изменилась. Проверьте соединение и скопируйте ещё раз (Ctrl+C).'),
    (N'grid.copyNotRead', N'kz', N'Ештеңе көшірілмеді: көшіретін деректер жүктелмеді немесе кесте осы уақытта өзгерді. Байланысты тексеріп, қайта көшіріңіз (Ctrl+C).'),
    (N'grid.copyCancelled', N'ru', N'Копирование остановлено. В буфере обмена осталось то, что было раньше.'),
    (N'grid.copyCancelled', N'kz', N'Көшіру тоқтатылды. Алмасу буферінде бұрынғы мазмұн қалды.'),
    (N'grid.copyRefused', N'ru', N'Строки готовы, но браузер не разрешил странице записать их в буфер обмена. Оставайтесь на этой странице и нажмите Ctrl+C ещё раз в течение минуты.'),
    (N'grid.copyRefused', N'kz', N'Жолдар дайын, бірақ браузер бетке алмасу буферіне жазуға рұқсат бермеді. Осы бетте қалып, бір минут ішінде Ctrl+C пернелерін қайта басыңыз.'),
    (N'grid.cutLoading', N'ru', N'Ничего не вырезано: часть выделенных строк ещё не загружена, и вырезание очистило бы значения, которых вы не видели. Скопируйте их (Ctrl+C), затем прокрутите к строкам и очистите их клавишей Delete.'),
    (N'grid.cutLoading', N'kz', N'Ештеңе қиып алынбады: таңдалған жолдардың бір бөлігі әлі жүктелмеген, қиып алу сіз көрмеген мәндерді өшірер еді. Оларды көшіріңіз (Ctrl+C), содан кейін жолдарға айналдырып, Delete пернесімен тазалаңыз.'),
    (N'grid.rowLoading', N'ru', N'Строка загружается — её можно будет изменить, как только она появится.'),
    (N'grid.editRowGone', N'ru', N'Строки уже нет в таблице: значение «{value}» не сохранено.'),
    (N'grid.editRowGone', N'kz', N'Жол кестеде енді жоқ: «{value}» мәні сақталмады.'),
    (N'grid.jumpRowGone', N'ru', N'Перейти некуда: этой строки уже нет в таблице, её удалили. Обновите список, из которого вы перешли.'),
    (N'grid.jumpRowGone', N'kz', N'Өтетін жер жоқ: бұл жол кестеде енді жоқ, ол жойылған. Өткен тізіміңізді жаңартыңыз.'),
    (N'grid.rowsNotLoaded', N'ru', N'Часть строк не загрузилась, они показаны серым. Причина:'),
    (N'grid.rowsNotLoaded', N'kz', N'Жолдардың бір бөлігі жүктелмеді, олар сұр түспен көрсетілген. Себебі:'),
    (N'grid.formulaOverride.noManualLeft', N'ru', N'Ручных значений в таблице больше нет, поэтому показаны все строки.'),
    (N'grid.formulaOverride.noManualLeft', N'kz', N'Кестеде қолмен енгізілген мәндер қалмады, сондықтан барлық жолдар көрсетілген.'),
    (N'grid.pasteLoading', N'ru', N'Загружаются строки для вставки…'),
    (N'grid.pasteLoading', N'kz', N'Кірістіруге арналған жолдар жүктелуде…'),
    (N'grid.query.applying', N'ru', N'Фильтр применяется…'),
    (N'grid.query.applying', N'kz', N'Сүзгі қолданылуда…'),
    (N'grid.query.columnGone', N'ru', N'Условие снято: колонка вам больше не видна ({columns}).'),
    (N'grid.query.columnGone', N'kz', N'Шарт алынды: баған сізге енді көрінбейді ({columns}).'),
    (N'grid.query.notApplied', N'ru', N'Фильтр не применён, показаны все строки'),
    (N'grid.query.notApplied', N'kz', N'Сүзгі қолданылмады, барлық жолдар көрсетілген'),
    (N'grid.query.retry', N'ru', N'Повторить'),
    (N'grid.query.retry', N'kz', N'Қайталау'),
    (N'grid.rowUnnamed', N'ru', N'без названия (…{mark})'),
    (N'grid.rowUnnamed', N'kz', N'атауы жоқ (…{mark})'),
    (N'grid.totalsLoading', N'ru', N'Итоги загружаются'),
    (N'grid.totalsLoading', N'kz', N'Қорытындылар жүктелуде'),
    (N'grid.totalsUnavailable', N'ru', N'Итоги пока недоступны, запрос повторится'),
    (N'grid.totalsUnavailable', N'kz', N'Қорытындылар әзірге қолжетімсіз, сұрау қайталанады'),
    (N'grid.rowLoading', N'kz', N'Жол жүктелуде — ол пайда болғанда оны өзгертуге болады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:ui-grid-paging ── кінець секції ──

-- COLL:ui-grid-paging ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.pasteReadOnly', N'en', N'Nothing was pasted: while its rows were loading, the sheet was closed for editing (it was submitted or its period was closed). The copied data is still in your clipboard: once the sheet is open for editing again, paste it once more.', 1),
    (N'grid.fillDownNotHere', N'en', N'Nothing was changed: Ctrl+D does not fill cells here. To fill down, drag the small square in the corner of the selection over rows that are loaded.', 1),
    (N'grid.copyLoading', N'en', N'Reading the rows to copy… Press Esc to stop.', 1),
    (N'grid.copyTotalsLoading', N'en', N'The totals are still loading and will be copied when they arrive. Press Esc to stop.', 1),
    (N'grid.copyDone', N'en', N'Copied to the clipboard. Rows: {count}.', 1),
    (N'grid.copyNotRead', N'en', N'Nothing was copied: the data to copy could not be loaded, or the table changed meanwhile. Check the connection and copy again (Ctrl+C).', 1),
    (N'grid.copyCancelled', N'en', N'Copying was stopped. The clipboard still holds what was there before.', 1),
    (N'grid.copyRefused', N'en', N'The rows are ready, but the browser did not let the page write to the clipboard. Stay on this page and press Ctrl+C again within a minute.', 1),
    (N'grid.cutLoading', N'en', N'Nothing was cut: some of the selected rows are not loaded yet, and cutting would clear values you have not seen. Copy them with Ctrl+C, then scroll to the rows and clear them with Delete.', 1),
    (N'grid.rowLoading', N'en', N'This row is loading — you can change it as soon as it appears.', 1),
    (N'grid.editRowGone', N'en', N'The row is no longer in the table: the value “{value}” was not saved.', 1),
    (N'grid.jumpRowGone', N'en', N'There is nowhere to go: the row is no longer in the table, it was deleted. Refresh the list you came from.', 1),
    (N'grid.rowsNotLoaded', N'en', N'Some rows were not loaded, they are shown in grey. Reason:', 1),
    (N'grid.formulaOverride.noManualLeft', N'en', N'There are no manual values left in the table, so all rows are shown.', 1),
    (N'grid.pasteLoading', N'en', N'Loading the rows for the paste…', 1),
    (N'grid.query.applying', N'en', N'Applying the filter…', 1),
    (N'grid.query.columnGone', N'en', N'Condition removed: you can no longer see this column ({columns}).', 1),
    (N'grid.query.notApplied', N'en', N'Filter not applied, all rows are shown', 1),
    (N'grid.query.retry', N'en', N'Retry', 1),
    (N'grid.rowUnnamed', N'en', N'unnamed (…{mark})', 1),
    (N'grid.totalsLoading', N'en', N'Totals are loading', 1),
    (N'grid.totalsUnavailable', N'en', N'Totals are unavailable for now, asking again', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:ui-grid-paging ── кінець секції ──
