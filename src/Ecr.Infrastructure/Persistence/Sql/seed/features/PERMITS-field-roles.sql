-- PERMITS:field-roles ── ru/kz: a permit value without a field of the needed role (integ-permit-field-roles, human 21.12) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerRoleMissing', N'ru', N'Разрешение не сохранено: в типе разрешения (реестр {registryCode}) ни одно поле не имеет роли «{role}», записать значение некуда. Попросите администратора открыть тип в «Типы разрешений» и опубликовать его заново.'),
    (N'err.ECR-PRM-0422.headerRoleMissing', N'kz', N'Рұқсат сақталмады: рұқсат түрінде ({registryCode} тізілімі) «{role}» рөлі бар өріс жоқ, мәнді жазатын жер жоқ. Әкімшіден «Рұқсат түрлері» бөлімінде осы түрді ашып, қайта жариялауды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PERMITS:field-roles ── end of the section ──

-- PERMITS:field-roles ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerRoleMissing', N'en', N'The permit was not saved: no field of the permit type (registry {registryCode}) has the role "{role}", so there is no place for the value. Ask an administrator to open the type in "Permit types" and publish it again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS:field-roles ── end of the section ──
