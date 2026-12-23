-- PERMITS:field-roles ── ru/kz: a permit value without a field of the needed role (integ-permit-field-roles, human 21.12) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerRoleMissing', N'ru', N'Разрешение не сохранено: в типе разрешения (реестр {registryCode}) ни одно поле не имеет роли «{role}», записать значение некуда. Попросите администратора открыть тип в «Типы разрешений» и опубликовать его заново.'),
    (N'consistency.rule.PERMIT_FIELD_ROLE_MISSING', N'ru', N'В типе разрешения нет поля с нужной ролью'),
    (N'consistency.rule.PERMIT_FIELD_ROLE_MISSING', N'kz', N'Рұқсат түрінде қажетті рөлі бар өріс жоқ'),
    (N'consistency.finding.PERMIT_FIELD_ROLE_MISSING', N'ru', N'Тип разрешения {typeCode}: ни одно поле не имеет роли {roles}. Эти значения не показываются в разрешениях и не участвуют в их выборе. Откройте тип в «Типы разрешений» и опубликуйте его заново.'),
    (N'consistency.finding.PERMIT_FIELD_ROLE_MISSING', N'kz', N'{typeCode} рұқсат түрі: {roles} рөлі бар өріс жоқ. Бұл мәндер рұқсаттарда көрсетілмейді және оларды таңдауға қатыспайды. «Рұқсат түрлері» бөлімінде осы түрді ашып, қайта жариялаңыз.'),
    (N'err.ECR-PRM-0422.headerRoleMissing', N'kz', N'Рұқсат сақталмады: рұқсат түрінде ({registryCode} тізілімі) «{role}» рөлі бар өріс жоқ, мәнді жазатын жер жоқ. Әкімшіден «Рұқсат түрлері» бөлімінде осы түрді ашып, қайта жариялауды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PERMITS:field-roles ── end of the section ──

-- PERMITS:field-roles ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerRoleMissing', N'en', N'The permit was not saved: no field of the permit type (registry {registryCode}) has the role "{role}", so there is no place for the value. Ask an administrator to open the type in "Permit types" and publish it again.', 1),
    (N'consistency.rule.PERMIT_FIELD_ROLE_MISSING', N'en', N'A permit type has no field with a needed role', 1),
    (N'consistency.finding.PERMIT_FIELD_ROLE_MISSING', N'en', N'Permit type {typeCode}: no field has the role {roles}. These values are not shown on permits and take no part in choosing a permit. Open the type in "Permit types" and publish it again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS:field-roles ── end of the section ──
