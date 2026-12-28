
-- GRID:lazy-pieces ── ru/kz: a part of the grid that is loaded for an action could not be loaded ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'grid.pasteNotLoaded', N'ru', N'Данные не вставлены: не загрузилась часть страницы, которая нужна для вставки. Проверьте соединение и вставьте ещё раз (Ctrl+V). Если не поможет, перезагрузите страницу.'),
    (N'grid.pasteNotLoaded', N'kz', N'Деректер кірістірілмеді: беттің кірістіруге қажет бөлігі жүктелмеді. Байланысты тексеріп, қайта кірістіріңіз (Ctrl+V). Көмектеспесе, бетті қайта жүктеңіз.'),
    (N'grid.goToCellNotLoaded', N'ru', N'Не удалось перейти к ячейке: не загрузилась часть страницы, которая нужна для перехода. Проверьте соединение и повторите действие. Если не поможет, перезагрузите страницу.'),
    (N'grid.goToCellNotLoaded', N'kz', N'Ұяшыққа өту мүмкін болмады: беттің өтуге қажет бөлігі жүктелмеді. Байланысты тексеріп, әрекетті қайталаңыз. Көмектеспесе, бетті қайта жүктеңіз.'),
    (N'grid.listNotLoaded', N'ru', N'Список не загрузился. Проверьте соединение, нажмите Esc и откройте ячейку ещё раз. Если не поможет, перезагрузите страницу.'),
    (N'grid.listNotLoaded', N'kz', N'Тізім жүктелмеді. Байланысты тексеріп, Esc пернесін басыңыз да, ұяшықты қайта ашыңыз. Көмектеспесе, бетті қайта жүктеңіз.'),
    (N'grid.filterNotLoaded', N'ru', N'Условие фильтра не открылось: не загрузилась часть страницы. Проверьте соединение и нажмите кнопку ещё раз. Если не поможет, перезагрузите страницу.'),
    (N'grid.filterNotLoaded', N'kz', N'Сүзгі шарты ашылмады: беттің бір бөлігі жүктелмеді. Байланысты тексеріп, түймені қайта басыңыз. Көмектеспесе, бетті қайта жүктеңіз.'),
    (N'grid.rowsLeftOutNotLoaded', N'ru', N'Строки добавлены, но не во все периоды: утверждённый период сам не меняется. Список строк и периодов не показан: не загрузилась часть страницы. Проверьте соединение и перезагрузите страницу. Чтобы строки учитывались в утверждённом периоде, попросите вернуть его в работу.'),
    (N'grid.rowsLeftOutNotLoaded', N'kz', N'Жолдар қосылды, бірақ барлық кезеңге емес: бекітілген кезең өздігінен өзгермейді. Жолдар мен кезеңдердің тізімі көрсетілмеді: беттің бір бөлігі жүктелмеді. Байланысты тексеріп, бетті қайта жүктеңіз. Жолдар бекітілген кезеңде есептелуі үшін оны жұмысқа қайтаруды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- GRID:lazy-pieces ── кінець секції ──

-- GRID:lazy-pieces ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'grid.pasteNotLoaded', N'en', N'Nothing was pasted: the part of the page needed for pasting could not be loaded. Check the connection and paste again (Ctrl+V). If that does not help, reload the page.', 1),
    (N'grid.goToCellNotLoaded', N'en', N'Could not go to the cell: the part of the page needed for this could not be loaded. Check the connection and repeat the action. If that does not help, reload the page.', 1),
    (N'grid.listNotLoaded', N'en', N'The list was not loaded. Check the connection, press Esc and open the cell again. If that does not help, reload the page.', 1),
    (N'grid.filterNotLoaded', N'en', N'The filter condition did not open: a part of the page could not be loaded. Check the connection and press the button again. If that does not help, reload the page.', 1),
    (N'grid.rowsLeftOutNotLoaded', N'en', N'Rows were added, but not to every period: an approved period does not change by itself. The list of the rows and the periods was not shown: a part of the page could not be loaded. Check the connection and reload the page. To count the rows in an approved period, have it returned to work.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- GRID:lazy-pieces ── кінець секції ──
