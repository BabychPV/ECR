-- PIB:cell-binding ── ru/kz: D-603 — вікно комірки, прив'язаної до PI (CellWindowSpec); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0422.cellWindow.partOutOfRange', N'ru', N'Граница окна ячейки: «{field}» = {value}, допустимо {min}…{max}.'),
    (N'err.ECR-INT-0422.cellWindow.partOutOfRange', N'kz', N'Ұяшық терезесінің шегі: «{field}» = {value}, рұқсат етілгені {min}…{max}.'),
    (N'err.ECR-INT-0409.mappingHasCellBindings', N'ru', N'Сопоставление поля «{sourceField}» питает {bindings} привязок ячеек к PI: сначала снимите их.'),
    (N'err.ECR-INT-0409.mappingHasCellBindings', N'kz', N'«{sourceField}» өрісінің сәйкестендіруі ұяшықтардың PI-ге {bindings} байланысын қоректендіреді: алдымен оларды алып тастаңыз.'),
    (N'err.ECR-INT-0422.cellWindow.lengthOutOfRange', N'ru', N'Окно ячейки для месяца {month}.{year} должно быть длиннее нуля и не длиннее {maxDays} суток (получилось {from} — {to}).'),
    (N'err.ECR-INT-0422.cellWindow.lengthOutOfRange', N'kz', N'{month}.{year} айына ұяшық терезесі нөлден ұзын және {maxDays} тәуліктен аспауы тиіс (шыққаны {from} — {to}).')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding ── кінець секції ──
-- PIB:cell-binding ── D-603: відмови вікна комірки; ru/kz — порцією PIB:cell-binding вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0422.cellWindow.partOutOfRange', N'en', N'Cell window bound: "{field}" = {value}, allowed {min}…{max}.', 1),
    (N'err.ECR-INT-0422.cellWindow.lengthOutOfRange', N'en', N'The cell window for month {month}.{year} must be longer than zero and at most {maxDays} days (got {from} — {to}).', 1),
    (N'err.ECR-INT-0409.mappingHasCellBindings', N'en', N'The mapping of field "{sourceField}" feeds {bindings} cell bindings to PI: remove them first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:cell-binding ── кінець секції ──
