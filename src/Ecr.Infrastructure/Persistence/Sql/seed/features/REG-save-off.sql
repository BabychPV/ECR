-- REG:save-off ── ru/kz: why the buttons of the registry draft are off and what to do ──
-- kz is a working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'registries.saveOff.unchanged', N'ru', N'Пока ничего не изменено. Измените поля, связи или правила ниже, затем впишите причину.'),
    (N'registries.saveOff.incomplete', N'ru', N'Поле или правило ниже заполнено не полностью. Заполните его до конца или удалите, затем сохраните.'),
    (N'registries.saveOff.reason', N'ru', N'Не указана причина. Впишите в поле слева, зачем нужно это изменение, затем сохраните.'),
    (N'registries.saveOff.conflict', N'ru', N'Тем временем этот справочник изменил кто-то другой. Нажмите ниже «{action}», затем внесите своё изменение снова.'),
    (N'registries.saveOff.unchanged', N'kz', N'Әзірге ештеңе өзгертілген жоқ. Төмендегі өрістерді, байланыстарды немесе ережелерді өзгертіп, содан кейін себебін жазыңыз.'),
    (N'registries.saveOff.incomplete', N'kz', N'Төмендегі өріс немесе ереже толық толтырылмаған. Оны соңына дейін толтырыңыз немесе жойыңыз, содан кейін сақтаңыз.'),
    (N'registries.saveOff.reason', N'kz', N'Себебі көрсетілмеген. Сол жақтағы өріске өзгерістің не үшін қажет екенін жазып, содан кейін сақтаңыз.'),
    (N'registries.saveOff.conflict', N'kz', N'Осы уақытта бұл анықтамалықты басқа біреу өзгертті. Төмендегі «{action}» түймесін басып, өзгерісіңізді қайта енгізіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- REG:save-off ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'registries.saveOff.unchanged', N'en', N'Nothing has been changed yet. Change the fields, relations or rules below, then write the reason.', 1),
    (N'registries.saveOff.incomplete', N'en', N'A field or a rule below is not filled in completely. Finish it or remove it, then save.', 1),
    (N'registries.saveOff.reason', N'en', N'The reason is missing. Write in the field on the left why the change is made, then save.', 1),
    (N'registries.saveOff.conflict', N'en', N'Someone else has changed this registry in the meantime. Press «{action}» below, then make your change again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
