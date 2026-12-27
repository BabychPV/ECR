-- R4:row-of-approved-month -- no row is added while an approved month of a year table is shown (`CreateRowHandler`, and with values
-- `PatchCellsHandler`); approvals without a
-- row mark on the card `approvedcontent` (`ApprovedContentHealthCheck`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-ACCS-0403.addRowMonthApproved', N'en', N'No row was added: the sheet is approved for {month}, and a new row would not be part of what was approved. Return {month} for editing, or open a period that is not approved and add the row there.', 1),
    (N'err.ECR-ACCS-0403.addRowsMonthApproved', N'en', N'Nothing was saved. New rows that cannot be added ({count}): {rowKeys}. The sheet is approved for {month}, and new rows would not be part of what was approved. Return {month} for editing, or open a period that is not approved and add the rows there.', 1),
    (N'err.ECR-ACCS-0403.newRowApprovedMonthValues', N'en', N'Nothing was saved. New rows with values of approved periods ({count}): {rowKeys}. The sheet is approved for {months}, and approved periods do not change. Clear the values of these periods in the new rows and save again: the rows are added for the periods that are not approved. To enter these values, first return {months} for editing.', 1),
    (N'health.approvedcontent.rowmark', N'en', N'Approved sheets without a row mark: {count}. A row added to the year later counts as theirs. Run tools/approved-content/Freeze-ApprovedBindings.sql: first with Mode=DryRun for the list, then with Mode=Apply.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-ACCS-0403.addRowMonthApproved', N'ru', N'Строка не добавлена: лист за {month} утверждён, и новая строка не вошла бы в утверждённое. Верните {month} на редактирование или откройте неутверждённый период и добавьте строку там.'),
    (N'err.ECR-ACCS-0403.addRowsMonthApproved', N'ru', N'Ничего не сохранено. Новые строки, которые нельзя добавить ({count}): {rowKeys}. Лист за {month} утверждён, и новые строки не вошли бы в утверждённое. Верните {month} на редактирование или откройте неутверждённый период и добавьте строки там.'),
    (N'err.ECR-ACCS-0403.addRowMonthApproved', N'kz', N'Жол қосылмады: {month} парағы бекітілген, жаңа жол бекітілген мазмұнға кірмес еді. {month} кезеңін өңдеуге қайтарыңыз немесе бекітілмеген кезеңді ашып, жолды сонда қосыңыз.'),
    (N'err.ECR-ACCS-0403.addRowsMonthApproved', N'kz', N'Ештеңе сақталмады. Қосуға болмайтын жаңа жолдар ({count}): {rowKeys}. {month} парағы бекітілген, жаңа жолдар бекітілген мазмұнға кірмес еді. {month} кезеңін өңдеуге қайтарыңыз немесе бекітілмеген кезеңді ашып, жолдарды сонда қосыңыз.'),
    (N'err.ECR-ACCS-0403.newRowApprovedMonthValues', N'ru', N'Ничего не сохранено. Новые строки со значениями утверждённых периодов ({count}): {rowKeys}. Лист утверждён за {months}, а утверждённые периоды не меняются. Очистите значения этих периодов в новых строках и сохраните снова: строки добавятся для неутверждённых периодов. Чтобы ввести эти значения, сначала верните {months} на редактирование.'),
    (N'err.ECR-ACCS-0403.newRowApprovedMonthValues', N'kz', N'Ештеңе сақталмады. Бекітілген кезеңдердің мәндері бар жаңа жолдар ({count}): {rowKeys}. Парақ {months} үшін бекітілген, ал бекітілген кезеңдер өзгермейді. Жаңа жолдардағы осы кезеңдердің мәндерін тазалап, қайта сақтаңыз: жолдар бекітілмеген кезеңдерге қосылады. Бұл мәндерді енгізу үшін алдымен {months} өңдеуге қайтарыңыз.'),
    (N'health.approvedcontent.rowmark', N'ru', N'Утверждённые листы без отметки строк: {count}. Строка, добавленная в год позже, считается и их строкой. Запустите tools/approved-content/Freeze-ApprovedBindings.sql: сначала с Mode=DryRun, чтобы получить список, затем с Mode=Apply.'),
    (N'health.approvedcontent.rowmark', N'kz', N'Жол белгісі жоқ бекітілген парақтар: {count}. Жылға кейін қосылған жол олардың да жолы болып саналады. tools/approved-content/Freeze-ApprovedBindings.sql іске қосыңыз: алдымен тізім алу үшін Mode=DryRun, содан кейін Mode=Apply.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
