-- PERMITS:field-roles ── ru/kz: a permit value without a field of the needed role (integ-permit-field-roles, human 21.12) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerRoleMissing', N'ru', N'Разрешение не сохранено: в типе разрешения (реестр {registryCode}) ни одно поле не имеет роли «{role}», записать значение некуда. Попросите администратора открыть тип в «Типы разрешений», выбрать поле для этой роли в блоке «Что использует система» и опубликовать тип.'),
    (N'err.ECR-PRM-0422.roleUnknown', N'ru', N'Роли «{role}» («{item}») не существует. Обновите страницу и сохраните тип ещё раз.'),
    (N'err.ECR-PRM-0422.roleUnknown', N'kz', N'«{role}» рөлі («{item}») жоқ. Бетті жаңартып, түрді қайта сақтаңыз.'),
    (N'err.ECR-PRM-0422.roleType', N'ru', N'Роль «{role}» не подходит столбцу «{item}»: его тип должен быть одним из {allowed}. Верните столбцу прежний тип или заведите новый столбец.'),
    (N'err.ECR-PRM-0422.roleType', N'kz', N'«{role}» рөлі «{item}» бағанына сәйкес келмейді: оның түрі {allowed} ішінен болуы керек. Бағанға бұрынғы түрін қайтарыңыз немесе жаңа баған жасаңыз.'),
    (N'err.ECR-PRM-0422.roleTaken', N'ru', N'Роль «{role}» имеют и «{other}», и «{item}», а может иметь только один. Уберите её у одного из них.'),
    (N'err.ECR-PRM-0422.roleTaken', N'kz', N'«{role}» рөлі «{other}» пен «{item}» екеуінде де бар, ал ол тек біреуінде бола алады. Оны біреуінен алып тастаңыз.'),
    (N'consistency.rule.FIELD_ROLE_MISSING', N'ru', N'Нет поля или таблицы с нужной ролью'),
    (N'consistency.rule.FIELD_ROLE_MISSING', N'kz', N'Қажетті рөлі бар өріс немесе кесте жоқ'),
    (N'consistency.finding.FIELD_ROLE_MISSING', N'ru', N'Справочник {registryCode}: ни одно поле или таблица не имеет роли {roles}, поэтому система не находит эти значения (вместо кода вещества берётся код записи). Для типа разрешения (PRM_…) опубликуйте тип заново в «Типы разрешений», а если замечание останется — обратитесь в поддержку; для другого справочника задайте роль полю в конструкторе справочника.'),
    (N'consistency.finding.FIELD_ROLE_MISSING', N'kz', N'{registryCode} анықтамалығы: {roles} рөлі бар өріс немесе кесте жоқ, сондықтан жүйе бұл мәндерді таппайды (зат кодының орнына жазба коды алынады). Рұқсат түрі (PRM_…) үшін түрді «Рұқсат түрлері» бөлімінде қайта жариялаңыз, ал ескерту қалса — қолдау қызметіне хабарласыңыз; басқа анықтамалық үшін өріске рөлді анықтамалық конструкторында беріңіз.'),
    (N'err.ECR-PRM-0422.headerRoleMissing', N'kz', N'Рұқсат сақталмады: рұқсат түрінде ({registryCode} тізілімі) «{role}» рөлі бар өріс жоқ, мәнді жазатын жер жоқ. Әкімшіден «Рұқсат түрлері» бөлімінде осы түрді ашып, «Жүйе не қолданады» бөлімінде осы рөлге өріс таңдап, түрді жариялауды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PERMITS:field-roles ── end of the section ──

-- PERMITS:field-roles ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRM-0422.headerRoleMissing', N'en', N'The permit was not saved: no field of the permit type (registry {registryCode}) has the role "{role}", so there is no place for the value. Ask an administrator to open the type in "Permit types", choose a field for this role in "What the system uses" and publish the type.', 1),
    (N'err.ECR-PRM-0422.roleUnknown', N'en', N'There is no role "{role}" ("{item}"). Refresh the page and save the type again.', 1),
    (N'err.ECR-PRM-0422.roleType', N'en', N'The role "{role}" doesn''t fit the column "{item}": its type must be one of {allowed}. Give the column its former type back, or add a new column.', 1),
    (N'err.ECR-PRM-0422.roleTaken', N'en', N'Both "{other}" and "{item}" have the role "{role}", but only one can. Remove it from one of them.', 1),
    (N'consistency.rule.FIELD_ROLE_MISSING', N'en', N'No field or table has a needed role', 1),
    (N'consistency.finding.FIELD_ROLE_MISSING', N'en', N'Registry {registryCode}: no field or table has the role {roles}, so the system can''t find these values (the entry code is used instead of a substance code). For a permit type (PRM_…), publish the type again in "Permit types"; if the finding stays, contact support. For another registry, give the role to a field in the registry constructor.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS:field-roles ── end of the section ──
