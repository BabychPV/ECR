-- DOC:migrate-locked-months -- a move to another template version never changes what a submitted or approved month shows: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'ru', N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: {lockedSheets}. В годовом шаблоне эти значения общие для всех месяцев. Верните эти месяцы в работу, перенесите документы и утвердите месяцы снова.'),
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'kz', N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: {lockedSheets}. Жылдық үлгіде бұл мәндер барлық айларға ортақ. Осы айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз.'),
    (N'documents.migrateRefusalLockedMonths', N'ru', N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: в годовом шаблоне эти значения общие для всех месяцев. Верните месяцы из списка в работу, перенесите документы и утвердите месяцы снова.'),
    (N'documents.migrateRefusalLockedMonths', N'kz', N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: жылдық үлгіде бұл мәндер барлық айларға ортақ. Тізімдегі айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'en', N'The move would change values that submitted or approved months show: {lockedSheets}. In a year template these values are shared by all months. Return these months to work, move the documents, then approve the months again.', 1),
    (N'documents.migrateRefusalLockedMonths', N'en', N'The move would change values that submitted or approved months show: in a year template these values are shared by all months. Return the listed months to work, move the documents, then approve the months again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:migrate-locked-months -- end of section --
