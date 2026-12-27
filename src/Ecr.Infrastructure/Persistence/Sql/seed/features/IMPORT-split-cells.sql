-- IMPORT:split-cells ── fx-import-split-month: cells divided between permits in the import preview and in the message after it ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'import.splitTitle', N'ru', N'Не будет записано ячеек, разделённых между разрешениями: {count}'),
    (N'import.splitTitle', N'kz', N'Рұқсаттар арасында бөлінген, жазылмайтын ұяшықтар: {count}'),
    (N'import.splitHint', N'ru', N'Остальное из файла будет записано. Пустая ячейка файла удалит части, только если вы её отметите. Одно число не говорит, к какому разрешению оно относится: после импорта введите часть для каждого разрешения в окне разделения.'),
    (N'import.splitHint', N'kz', N'Файлдың қалғаны жазылады. Файлдағы бос ұяшық бөліктерді тек сіз белгілесеңіз ғана жояды. Бір сан қай рұқсатқа жататынын көрсетпейді: импорттан кейін бөлу терезесінде әр рұқсаттың бөлігін енгізіңіз.'),
    (N'import.splitHidden', N'ru', N'Разрешения этой таблицы вам не показаны. Обратитесь к сотруднику, который их видит: он введёт части или очистит ячейку.'),
    (N'import.splitHidden', N'kz', N'Бұл кестенің рұқсаттары сізге көрсетілмейді. Оларды көретін қызметкерге жүгініңіз: ол бөліктерді енгізеді немесе ұяшықты тазалайды.'),
    (N'jobs.importAppliedPartly', N'ru', N'Применено ячеек: {cells}; сообщений проверки: {validationCount}. Не записано ячеек, разделённых между разрешениями: {left} ({first}). Откройте тот же файл в импорте ещё раз, чтобы увидеть их все, и введите часть для каждого разрешения в окне разделения.'),
    (N'jobs.importAppliedPartly', N'kz', N'Қолданылған ұяшықтар: {cells}; тексеру хабарлары: {validationCount}. Рұқсаттар арасында бөлінгендіктен жазылмаған ұяшықтар: {left} ({first}). Барлығын көру үшін сол файлды импортта қайта ашыңыз және бөлу терезесінде әр рұқсаттың бөлігін енгізіңіз.'),
    (N'import.splitParts', N'ru', N'Части'),
    (N'import.splitParts', N'kz', N'Бөліктер'),
    (N'import.splitNoValue', N'ru', N'не введено'),
    (N'import.splitNoValue', N'kz', N'енгізілмеген'),
    (N'import.splitReplace', N'ru', N'Очистить ячейку и удалить эти части'),
    (N'import.splitReplace', N'kz', N'Ұяшықты тазалап, осы бөліктерді жою'),
    (N'import.splitOneNumber', N'ru', N'Одно число на несколько разрешений'),
    (N'import.splitOneNumber', N'kz', N'Бірнеше рұқсатқа бір сан'),
    (N'import.splitOpen', N'ru', N'Разделить между разрешениями'),
    (N'import.splitOpen', N'kz', N'Рұқсаттар арасында бөлу'),
    (N'import.splitLeftTitle', N'ru', N'Импорт выполнен, но не записано ячеек: {count}'),
    (N'import.splitLeftTitle', N'kz', N'Импорт орындалды, бірақ жазылмаған ұяшықтар: {count}'),
    (N'import.splitLeftHint', N'ru', N'Эти ячейки разделены между разрешениями и сохранили прежние значения. Откройте ячейку, чтобы ввести части.'),
    (N'import.splitLeftHint', N'kz', N'Бұл ұяшықтар рұқсаттар арасында бөлінген, бұрынғы мәндері сақталды. Бөліктерді енгізу үшін ұяшықты ашыңыз.'),
    (N'import.splitLeftMore', N'ru', N'И ещё ячеек: {count}. Полный список покажет повторный просмотр того же файла.'),
    (N'import.splitLeftMore', N'kz', N'Тағы ұяшықтар: {count}. Толық тізімді сол файлды қайта қарау көрсетеді.'),
    (N'err.ECR-IMP-0422.splitNotReplaceable', N'ru', N'Ничего не записано: отмеченную ячейку «{columnCode}» нельзя заменить из файла. Удалить части можно только пустой ячейкой файла. Откройте файл в импорте ещё раз и отметьте ячейки заново.'),
    (N'err.ECR-IMP-0422.splitNotReplaceable', N'kz', N'Ештеңе жазылмады: белгіленген «{columnCode}» ұяшығын файлдан ауыстыруға болмайды. Бөліктерді тек файлдағы бос ұяшық жоя алады. Файлды импортта қайта ашып, ұяшықтарды қайта белгілеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'import.splitTitle', N'en', N'{count} cell(s) divided between permits will not be written', 1),
    (N'import.splitHint', N'en', N'The rest of the file will be written. A cell that is empty in the file deletes the parts only if you mark it. One number does not say which permit it belongs to: after the import, enter a part for each permit in the split window.', 1),
    (N'import.splitHidden', N'en', N'You do not see the permits of this table. Ask somebody who does: they can enter the parts or clear the cell.', 1),
    (N'jobs.importAppliedPartly', N'en', N'Applied cells: {cells}; validation messages: {validationCount}. Not written, because they are divided between permits: {left} ({first}). Open the same file in the import again to see all of them, and enter a part for each permit in the split window.', 1),
    (N'import.splitParts', N'en', N'Parts', 1),
    (N'import.splitNoValue', N'en', N'not entered', 1),
    (N'import.splitReplace', N'en', N'Clear the cell and delete these parts', 1),
    (N'import.splitOneNumber', N'en', N'One number for several permits', 1),
    (N'import.splitOpen', N'en', N'Split between permits', 1),
    (N'import.splitLeftTitle', N'en', N'Imported, but {count} cell(s) were not written', 1),
    (N'import.splitLeftHint', N'en', N'These cells are divided between permits and kept the values they had. Open a cell to enter its parts.', 1),
    (N'import.splitLeftMore', N'en', N'And {count} more. Open the same file in the import again for the full list.', 1),
    (N'err.ECR-IMP-0422.splitNotReplaceable', N'en', N'Nothing was written: the marked cell "{columnCode}" cannot be replaced from the file. Only a cell that is empty in the file can delete parts. Open the file in the import again and mark the cells anew.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- IMPORT:split-cells ── end of section ──
