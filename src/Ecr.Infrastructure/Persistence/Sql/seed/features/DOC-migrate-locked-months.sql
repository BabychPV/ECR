-- DOC:migrate-locked-months -- a move to another template version never changes what a submitted or approved month shows: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'ru', N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: {lockedSheets}. Колонки: {columns}. В годовом шаблоне эти значения общие для всех месяцев, или их даёт другая привязка методологии, или новая версия скрывает колонку; что получится, видно только после расчёта. Верните эти месяцы в работу, перенесите документы и утвердите месяцы снова.'),
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'kz', N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: {lockedSheets}. Бағандар: {columns}. Жылдық үлгіде бұл мәндер барлық айларға ортақ немесе оларды әдістеменің басқа байланысы береді, немесе жаңа нұсқа бағанды жасырады; нәтиже есептеуден кейін ғана белгілі болады. Осы айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз.'),
    (N'documents.migrateRefusalLockedMonths', N'ru', N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: в годовом шаблоне эти значения общие для всех месяцев, или их даёт другая привязка методологии, или новая версия скрывает колонку. Колонки названы ниже. Верните месяцы из списка в работу, перенесите документы и утвердите месяцы снова.'),
    (N'documents.migrateRefusalLockedMonths', N'kz', N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: жылдық үлгіде бұл мәндер барлық айларға ортақ немесе оларды әдістеменің басқа байланысы береді, немесе жаңа нұсқа бағанды жасырады. Бағандар төменде көрсетілген. Тізімдегі айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз.'),
    (N'documents.migrateKindDefaultValue', N'ru', N'Другое значение по умолчанию'),
    (N'documents.migrateKindDefaultValue', N'kz', N'Басқа әдепкі мән'),
    (N'documents.migrateKindLockedMonthValue', N'ru', N'Изменится или исчезнет в утверждённых месяцах'),
    (N'documents.migrateKindLockedMonthValue', N'kz', N'Бекітілген айларда өзгереді немесе көрінбейді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'en', N'The move would change values that submitted or approved months show: {lockedSheets}. Columns: {columns}. In a year template these values are shared by all months, or another methodology binding gives them, or the new version hides the column; the result is known only after the calculation. Return these months to work, move the documents, then approve the months again.', 1),
    (N'documents.migrateRefusalLockedMonths', N'en', N'The move would change values that submitted or approved months show: in a year template these values are shared by all months, or another methodology binding gives them, or the new version hides the column. The columns are named below. Return the listed months to work, move the documents, then approve the months again.', 1),
    (N'documents.migrateKindDefaultValue', N'en', N'Another default value', 1),
    (N'documents.migrateKindLockedMonthValue', N'en', N'Would change or disappear in approved months', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:migrate-locked-months -- end of section --
