-- COLL:ui-grid-paging ── ru/kz: DESIGN-doc-server-paging §1 — строка большой таблицы, ещё не загруженная при прокрутке (серый заполнитель); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.rowLoading', N'ru', N'Строка загружается — её можно будет изменить, как только она появится.'),
    (N'grid.copyLoading', N'ru', N'Ничего не скопировано: часть выделенных строк ещё не загружена. Прокрутите к ним или выделите меньше строк и скопируйте ещё раз.'),
    (N'grid.copyLoading', N'kz', N'Ештеңе көшірілмеді: таңдалған жолдардың бір бөлігі әлі жүктелмеген. Оларға дейін айналдырыңыз немесе азырақ жол таңдап, қайта көшіріңіз.'),
    (N'grid.copyTotalsLoading', N'ru', N'Ничего не скопировано: итоги ещё не загружены. Подождите, пока они появятся, и скопируйте ещё раз.'),
    (N'grid.copyTotalsLoading', N'kz', N'Ештеңе көшірілмеді: қорытындылар әлі жүктелмеген. Олар пайда болғанша күтіп, қайта көшіріңіз.'),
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
    (N'grid.rowLoading', N'en', N'This row is loading — you can change it as soon as it appears.', 1),
    (N'grid.copyLoading', N'en', N'Nothing was copied: some of the selected rows are not loaded yet. Scroll to them or select fewer rows, and copy again.', 1),
    (N'grid.copyTotalsLoading', N'en', N'Nothing was copied: the totals are not loaded yet. Wait until they appear and copy again.', 1),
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
