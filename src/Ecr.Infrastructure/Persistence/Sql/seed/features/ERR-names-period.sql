-- ERR-names-period ── changed texts: the period, the state, the unit; what to do next ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-DOC-0409.rekeyLocked', N'en', N'The document key cannot be changed: sheet {sheetDefId} for period {periodKey} is {reason}.', N'The document key cannot be changed: sheet "{sheetDefId}" for {periodKey} is in the state "{reason}". Return the sheet to work first, then change the key.'),
    (N'err.ECR-DOC-0409.rekeyLocked', N'ru', N'Ключ документа нельзя изменить: лист {sheetDefId} за период {periodKey} — {reason}.', N'Ключ документа нельзя изменить: лист «{sheetDefId}» за период «{periodKey}» в состоянии «{reason}». Сначала верните лист в работу, затем измените ключ.'),
    (N'err.ECR-DOC-0409.rekeyLocked', N'kz', N'Құжат кілтін өзгертуге болмайды: {periodKey} кезеңіне арналған {sheetDefId} парағы — {reason}.', N'Құжат кілтін өзгертуге болмайды: «{periodKey}» кезеңіндегі «{sheetDefId}» парағының күйі — «{reason}». Алдымен парақты жұмысқа қайтарыңыз, содан кейін кілтті өзгертіңіз.'),
    (N'err.ECR-DOC-0409.deleteNotDraft', N'en', N'Only a draft document can be deleted; sheet {sheetDefId} for period {periodKey} is {reason}.', N'Only a draft document can be deleted; sheet "{sheetDefId}" for {periodKey} is in the state "{reason}". A document that was submitted is kept: correct its data instead of deleting it.'),
    (N'err.ECR-DOC-0409.deleteNotDraft', N'ru', N'Удалить можно только документ-черновик; лист {sheetDefId} за период {periodKey} — {reason}.', N'Удалить можно только документ-черновик; лист «{sheetDefId}» за период «{periodKey}» в состоянии «{reason}». Поданный документ сохраняется: исправьте его данные, а не удаляйте его.'),
    (N'err.ECR-DOC-0409.deleteNotDraft', N'kz', N'Тек нобай құжатты жоюға болады; {periodKey} кезеңіне арналған {sheetDefId} парағы — {reason}.', N'Тек нобай құжатты жоюға болады; «{periodKey}» кезеңіндегі «{sheetDefId}» парағының күйі — «{reason}». Тапсырылған құжат сақталады: оны жоймай, деректерін түзетіңіз.'),
    (N'err.ECR-DOC-0422.approvalRouteConsecutiveRole', N'en', N'Steps {stepA} and {stepB} share the same role {roleId}: the second one would be passed by the same person right after the first, so it adds no approval.', N'Steps {stepA} and {stepB} have the same role: the second one would be passed by the same person right after the first, so it adds no approval. Choose another role for one of them, or remove it.'),
    (N'err.ECR-DOC-0422.approvalRouteConsecutiveRole', N'ru', N'У шагов {stepA} и {stepB} одна и та же роль {roleId}: второй шаг прошёл бы тот же человек сразу после первого, поэтому он ничего не добавляет к согласованию.', N'У шагов {stepA} и {stepB} одна и та же роль: второй шаг прошёл бы тот же человек сразу после первого, поэтому он ничего не добавляет к согласованию. Выберите для одного из них другую роль или удалите его.'),
    (N'err.ECR-DOC-0422.approvalRouteConsecutiveRole', N'kz', N'{stepA} және {stepB} қадамдарының рөлі бірдей — {roleId}: екінші қадамды біріншіден кейін бірден сол адам өтер еді, сондықтан ол келісуге ештеңе қоспайды.', N'{stepA} және {stepB} қадамдарының рөлі бірдей: екінші қадамды біріншіден кейін бірден сол адам өтер еді, сондықтан ол келісуге ештеңе қоспайды. Олардың біріне басқа рөл таңдаңыз немесе оны алып тастаңыз.'),
    (N'err.ECR-INT-0422.sourceUnitMismatch', N'en', N'Attribute "{sourcePath}" reports unit "{actualUnitCode}", but the mapping declares unit {declaredUnitId}. Collection has stopped.', N'Attribute "{sourcePath}" reports unit "{actualUnitCode}", but the mapping declares unit "{declaredUnitId}". Collection has stopped. Correct the unit in the mapping or in the source, then start the collection again.'),
    (N'err.ECR-INT-0422.sourceUnitMismatch', N'ru', N'Атрибут «{sourcePath}» сообщает единицу измерения «{actualUnitCode}», а в сопоставлении объявлена единица {declaredUnitId}. Сбор данных остановлен.', N'Атрибут «{sourcePath}» сообщает единицу измерения «{actualUnitCode}», а в сопоставлении объявлена единица «{declaredUnitId}». Сбор данных остановлен. Исправьте единицу в сопоставлении или в источнике и запустите сбор ещё раз.'),
    (N'err.ECR-INT-0422.sourceUnitMismatch', N'kz', N'«{sourcePath}» атрибуты «{actualUnitCode}» өлшем бірлігін хабарлайды, ал сәйкестендіруде {declaredUnitId} бірлігі жарияланған. Деректерді жинау тоқтатылды.', N'«{sourcePath}» атрибуты «{actualUnitCode}» өлшем бірлігін хабарлайды, ал сәйкестендіруде «{declaredUnitId}» бірлігі жарияланған. Деректерді жинау тоқтатылды. Бірлікті сәйкестендіруде немесе дереккөзде түзетіп, жинауды қайта іске қосыңыз.'),
    (N'err.ECR-CALC-4222.inputCellsOverBudget', N'en', N'Methodology {code} bound to table {tableInstanceId} has {cells} input cells, more than the limit of {limit} per binding. Check the data and the binding rule, or raise Calculations:MaxInputCellsPerBinding.', N'Methodology {code} takes {cells} input cells from one bound table, more than the limit of {limit}. Nothing was calculated with it. Check the data and the rule of the binding, or ask the administrator to raise Calculations:MaxInputCellsPerBinding.'),
    (N'err.ECR-CALC-4222.inputCellsOverBudget', N'ru', N'У методики {code}, привязанной к таблице {tableInstanceId}, входных ячеек — {cells}, это больше лимита {limit} на одну привязку. Проверьте данные и правило привязки или увеличьте Calculations:MaxInputCellsPerBinding.', N'Методика {code} берёт из одной привязанной таблицы входных ячеек — {cells}, это больше лимита {limit}. Расчёт по ней не выполнен. Проверьте данные и правило привязки или попросите администратора увеличить Calculations:MaxInputCellsPerBinding.'),
    (N'err.ECR-CALC-4222.inputCellsOverBudget', N'kz', N'{tableInstanceId} кестесіне байланыстырылған {code} әдістемесінде {cells} кіріс ұяшық бар, бұл бір байланыстыруға арналған {limit} шегінен көп. Деректер мен байланыстыру ережесін тексеріңіз немесе Calculations:MaxInputCellsPerBinding мәнін арттырыңыз.', N'{code} әдістемесі байланыстырылған бір кестеден {cells} кіріс ұяшық алады, бұл {limit} шегінен көп. Ол бойынша есептеу орындалмады. Деректер мен байланыстыру ережесін тексеріңіз немесе әкімшіден Calculations:MaxInputCellsPerBinding мәнін арттыруды сұраңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'editAssign.level.None', N'en', N'No access', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'editAssign.level.None', N'ru', N'Нет доступа'),
    (N'editAssign.level.None', N'kz', N'Қолжетімділік жоқ')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- ERR-names-period ── end of section ──
