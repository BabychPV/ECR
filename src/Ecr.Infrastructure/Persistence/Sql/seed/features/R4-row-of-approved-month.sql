-- R4:row-of-approved-month -- no row is added while an approved month of a year table is shown (`CreateRowHandler`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-ACCS-0403.addRowMonthApproved', N'en', N'No row was added: the sheet is approved for {month}, and a new row would not be part of what was approved. Return {month} for editing, or open a month that is not approved and add the row there.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-ACCS-0403.addRowMonthApproved', N'ru', N'Строка не добавлена: лист за {month} утверждён, и новая строка не вошла бы в утверждённое. Верните {month} на редактирование или откройте неутверждённый месяц и добавьте строку там.'),
    (N'err.ECR-ACCS-0403.addRowMonthApproved', N'kz', N'Жол қосылмады: {month} парағы бекітілген, жаңа жол бекітілген мазмұнға кірмес еді. {month} айын өңдеуге қайтарыңыз немесе бекітілмеген айды ашып, жолды сонда қосыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
