-- EXPORT:marks-of-numbers: a file of a document says about its numbers what the page says (Excel comment, note of the CSV archive), and the
-- import does not empty a required cell, as typing does not.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'export.mark.typedOverFormula', N'ru', N'Это число введено поверх формулы. Формула эту ячейку не рассчитывает.'),
    (N'export.mark.typedOverFormula', N'kz', N'Бұл сан формуланың үстіне енгізілген. Формула бұл ұяшықты есептемейді.'),
    (N'export.mark.divided', N'ru', N'Это число разделено между разрешениями. Меняйте его в документе, там же, где его части.'),
    (N'export.mark.divided', N'kz', N'Бұл сан рұқсаттар арасында бөлінген. Оны бөліктері тұрған құжаттың өзінде өзгертіңіз.'),
    (N'export.mark.rowAfterApproval', N'ru', N'Эта строка добавлена после утверждения периода этого файла, поэтому в суммы этого периода не входит. Чтобы учесть её, верните период в работу и утвердите его снова.'),
    (N'export.mark.rowAfterApproval', N'kz', N'Бұл жол осы файлдың кезеңі бекітілгеннен кейін қосылған, сондықтан сол кезеңнің сомаларына кірмейді. Оны есепке алу үшін кезеңді жұмысқа қайтарып, қайта бекітіңіз.'),
    (N'err.ECR-CELL-0422.importRequiredEmptied', N'ru', N'Столбец обязательный, а в файле ячейка пустая. Сохранённое значение остаётся: верните его в файл или введите другое.'),
    (N'err.ECR-CELL-0422.importRequiredEmptied', N'kz', N'Баған міндетті, ал файлда ұяшық бос. Сақталған мән қалады: оны файлға қайтарыңыз немесе басқасын енгізіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'export.mark.typedOverFormula', N'en', N'This number was typed over the formula. The formula does not calculate this cell.', 1),
    (N'export.mark.divided', N'en', N'This number is divided between permits. Change it in the document, where its parts are.', 1),
    (N'export.mark.rowAfterApproval', N'en', N'This row was added after the period of this file was approved, so the sums of that period leave it out. To count it, return the period to work, then approve it again.', 1),
    (N'err.ECR-CELL-0422.importRequiredEmptied', N'en', N'The column is required, and the cell is empty in the file. The stored value stays: put it back into the file or enter another one.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
