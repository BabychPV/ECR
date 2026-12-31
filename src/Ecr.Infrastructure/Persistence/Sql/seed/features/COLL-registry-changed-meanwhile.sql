-- COLL:registry-changed-meanwhile -- F404: a record changed after the check of a file or during a synchronisation is left out and named --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REG-4093.importRowChanged', N'ru', N'Не записано: после проверки файла кто-то другой изменил, создал или удалил эту запись. Выберите файл снова: проверка покажет сохранённые сейчас значения, и его можно будет применить.'),
    (N'err.ECR-REG-4093.importRowChanged', N'kz', N'Жазылмады: файл тексерілгеннен кейін басқа біреу бұл жазбаны өзгертті, жасады немесе жойды. Файлды қайта таңдаңыз: тексеру қазір сақталған мәндерді көрсетеді, содан кейін оны қолдануға болады.'),
    (N'err.ECR-REG-4093.syncEntryChanged', N'ru', N'Не записано: запись изменили, пока шла синхронизация. Изменение остаётся; следующая синхронизация снова сравнит запись с источником. Делать ничего не нужно.'),
    (N'err.ECR-REG-4093.syncEntryChanged', N'kz', N'Жазылмады: синхрондау жүріп жатқанда жазба өзгертілді. Өзгеріс сақталады; келесі синхрондау жазбаны дереккөзбен қайта салыстырады. Ештеңе істеудің қажеті жоқ.'),
    (N'registry.import.conflictsTitle', N'ru', N'Строки, пропущенные из-за изменения записей за это время: {count}'),
    (N'registry.import.conflictsTitle', N'kz', N'Осы уақытта жазбалары өзгергендіктен өткізіп жіберілген жолдар: {count}'),
    (N'registry.import.conflictsHint', N'ru', N'Остальные строки файла записаны. Записи ниже сохраняют то, что кто-то другой сохранил после проверки. Чтобы записать и их, выберите файл снова и проверьте значения.'),
    (N'registry.import.conflictsHint', N'kz', N'Файлдың қалған жолдары жазылды. Төмендегі жазбаларда тексеруден кейін басқа біреу сақтаған мәндер қалады. Оларды да жазу үшін файлды қайта таңдап, мәндерді тексеріңіз.'),
    (N'registry.import.conflictsNothing', N'ru', N'Ничего не записано: других изменений в файле нет. Записи ниже сохраняют то, что кто-то другой сохранил после проверки. Чтобы записать их, выберите файл снова и проверьте значения.'),
    (N'registry.import.conflictsNothing', N'kz', N'Ештеңе жазылмады: файлда басқа өзгерістер жоқ. Төмендегі жазбаларда тексеруден кейін басқа біреу сақтаған мәндер қалады. Оларды жазу үшін файлды қайта таңдап, мәндерді тексеріңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REG-4093.importRowChanged', N'en', N'Not written: after the file was checked, someone else changed, created or deleted this entry. Choose the file again: the check then shows the values stored now, and you can apply it.', 1),
    (N'err.ECR-REG-4093.syncEntryChanged', N'en', N'Not written: the entry was changed while the synchronisation was running. The change stays; the next synchronisation compares the entry with the source again. Nothing has to be done.', 1),
    (N'registry.import.conflictsTitle', N'en', N'Rows left out because their entries were changed meanwhile: {count}', 1),
    (N'registry.import.conflictsHint', N'en', N'The other rows of the file were written. The entries below keep what someone else saved after the check. To write them too, choose the file again and check the values.', 1),
    (N'registry.import.conflictsNothing', N'en', N'Nothing was written: the file has no other changes. The entries below keep what someone else saved after the check. To write them, choose the file again and check the values.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:registry-changed-meanwhile -- end --
