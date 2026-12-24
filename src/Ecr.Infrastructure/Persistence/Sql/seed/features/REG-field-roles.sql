-- REG:field-roles ── ru/kz: roles of registry and document header fields (integ-registry-field-roles, human 22.12) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REG-0422.fieldRoleMissing', N'ru', N'В справочнике {registryCode} ни одно поле не имеет роли «{role}», поэтому его коды прочитать нельзя. Откройте справочник в конструкторе и дайте эту роль полю с кодом.'),
    (N'err.ECR-REG-0422.fieldRoleMissing', N'kz', N'{registryCode} анықтамалығында «{role}» рөлі бар өріс жоқ, сондықтан оның кодтарын оқу мүмкін емес. Анықтамалықты конструкторда ашып, осы рөлді код өрісіне беріңіз.'),
    (N'err.ECR-REG-0422.fieldRoleUnknown', N'ru', N'Полю «{fieldCode}» нельзя дать или снять роль «{role}» здесь. Доступные роли: {allowed}.'),
    (N'err.ECR-REG-0422.fieldRoleUnknown', N'kz', N'«{fieldCode}» өрісіне «{role}» рөлін мұнда беруге немесе алуға болмайды. Қолжетімді рөлдер: {allowed}.'),
    (N'err.ECR-REG-0422.fieldRoleType', N'ru', N'Роль «{role}» не подходит полю «{fieldCode}»: тип поля должен быть одним из {allowed}. Выберите другое поле.'),
    (N'err.ECR-REG-0422.fieldRoleType', N'kz', N'«{role}» рөлі «{fieldCode}» өрісіне сәйкес келмейді: өріс түрі {allowed} ішінен болуы керек. Басқа өрісті таңдаңыз.'),
    (N'err.ECR-REG-0422.fieldRoleTaken', N'ru', N'Роль «{role}» может иметь только одно поле, а выбрана у нескольких: {allowed}. Оставьте её у одного поля.'),
    (N'err.ECR-REG-0422.fieldRoleTaken', N'kz', N'«{role}» рөлі тек бір өрісте бола алады, ал ол бірнешеуінде таңдалған: {allowed}. Оны бір өрісте қалдырыңыз.'),
    (N'err.ECR-REG-0422.fieldRoleOfNaeTree', N'ru', N'В дереве НАЕ роль «{role}» остаётся у поля «{allowed}»: система сама записывает в него номер источника. Верните роль этому полю и сохраните.'),
    (N'err.ECR-REG-0422.fieldRoleOfNaeTree', N'kz', N'НАЕ ағашында «{role}» рөлі «{allowed}» өрісінде қалады: жүйе дереккөз нөмірін соған өзі жазады. Рөлді осы өріске қайтарып, сақтаңыз.'),
    (N'err.ECR-TMPL-0422.headerFieldRoleUnknown', N'ru', N'Роли «{role}» для полей шапки нет. Доступные роли: {allowed}.'),
    (N'err.ECR-TMPL-0422.headerFieldRoleUnknown', N'kz', N'Тақырып өрістері үшін «{role}» рөлі жоқ. Қолжетімді рөлдер: {allowed}.'),
    (N'err.ECR-TMPL-0422.headerFieldRoleType', N'ru', N'Роль «{role}» не подходит полю шапки «{headerFieldCode}»: тип поля должен быть одним из {allowed}.'),
    (N'err.ECR-TMPL-0422.headerFieldRoleType', N'kz', N'«{role}» рөлі «{headerFieldCode}» тақырып өрісіне сәйкес келмейді: өріс түрі {allowed} ішінен болуы керек.'),
    (N'err.ECR-TMPL-0422.headerFieldRoleTaken', N'ru', N'Роль «{role}» уже имеет поле шапки «{allowed}». Сначала снимите её там, затем дайте полю «{headerFieldCode}».'),
    (N'err.ECR-TMPL-0422.headerFieldRoleTaken', N'kz', N'«{role}» рөлі «{allowed}» тақырып өрісінде бар. Алдымен оны сол жерден алып, содан кейін «{headerFieldCode}» өрісіне беріңіз.'),
    (N'fieldRoles.label', N'ru', N'Роль'),
    (N'fieldRoles.label', N'kz', N'Рөлі'),
    (N'fieldRoles.labelFor', N'ru', N'Роль поля {field}'),
    (N'fieldRoles.labelFor', N'kz', N'{field} өрісінің рөлі'),
    (N'fieldRoles.hint', N'ru', N'По роли система находит это поле, каким бы ни был его код. Одну роль имеет одно поле.'),
    (N'fieldRoles.hint', N'kz', N'Жүйе бұл өрісті коды қандай болса да рөлі бойынша табады. Бір рөл бір өрісте ғана болады.'),
    (N'fieldRoles.none', N'ru', N'Без роли'),
    (N'fieldRoles.none', N'kz', N'Рөлсіз'),
    (N'fieldRoles.substanceCode', N'ru', N'Код вещества'),
    (N'fieldRoles.substanceCode', N'kz', N'Зат коды'),
    (N'fieldRoles.naeCode', N'ru', N'Код источника (НАЕ)'),
    (N'fieldRoles.naeCode', N'kz', N'Дереккөз коды (НАЕ)'),
    (N'fieldRoles.facility', N'ru', N'Объект документа'),
    (N'fieldRoles.facility', N'kz', N'Құжат объектісі')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- REG:field-roles ── end of the section ──

-- REG:field-roles ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REG-0422.fieldRoleMissing', N'en', N'No field of the registry {registryCode} has the role "{role}", so its codes can''t be read. Open the registry in the constructor and give this role to the field that holds the code.', 1),
    (N'err.ECR-REG-0422.fieldRoleUnknown', N'en', N'The role "{role}" can''t be given to or taken from the field "{fieldCode}" here. Roles you can use: {allowed}.', 1),
    (N'err.ECR-REG-0422.fieldRoleType', N'en', N'The role "{role}" doesn''t fit the field "{fieldCode}": its type must be one of {allowed}. Choose another field.', 1),
    (N'err.ECR-REG-0422.fieldRoleTaken', N'en', N'Only one field can have the role "{role}", but several do: {allowed}. Keep it on one field.', 1),
    (N'err.ECR-REG-0422.fieldRoleOfNaeTree', N'en', N'In the NAE tree the role "{role}" stays on the field "{allowed}": the system itself writes the source number there. Give the role back to that field and save.', 1),
    (N'err.ECR-TMPL-0422.headerFieldRoleUnknown', N'en', N'There is no role "{role}" for header fields. Roles you can use: {allowed}.', 1),
    (N'err.ECR-TMPL-0422.headerFieldRoleType', N'en', N'The role "{role}" doesn''t fit the header field "{headerFieldCode}": its type must be one of {allowed}.', 1),
    (N'err.ECR-TMPL-0422.headerFieldRoleTaken', N'en', N'The header field "{allowed}" already has the role "{role}". Remove it there first, then give it to "{headerFieldCode}".', 1),
    (N'fieldRoles.label', N'en', N'Role', 1),
    (N'fieldRoles.labelFor', N'en', N'Role of the field {field}', 1),
    (N'fieldRoles.hint', N'en', N'The system finds this field by its role, whatever its code is. Only one field can have a role.', 1),
    (N'fieldRoles.none', N'en', N'No role', 1),
    (N'fieldRoles.substanceCode', N'en', N'Substance code', 1),
    (N'fieldRoles.naeCode', N'en', N'Source code (NAE)', 1),
    (N'fieldRoles.facility', N'en', N'Facility of the document', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

-- The refusal named a field code; now any field with the role will do.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-PRM-0422.bindingFacilityFieldMissing', N'en',
     N'To pick a permit by facility the template header must have the field "{fieldCode}".',
     N'To choose a permit by facility, a header field of the template must have the role "Facility of the document". Set it in the header fields of the template version.'),
    (N'err.ECR-PRM-0422.bindingFacilityFieldMissing', N'ru',
     N'Чтобы выбирать разрешение по объекту, в шапке шаблона должно быть поле «{fieldCode}».',
     N'Чтобы выбирать разрешение по объекту, поле шапки шаблона должно иметь роль «Объект документа». Задайте её в полях шапки версии шаблона.'),
    (N'err.ECR-PRM-0422.bindingFacilityFieldMissing', N'kz',
     N'Рұқсатты объект бойынша таңдау үшін үлгі тақырыбында «{fieldCode}» өрісі болуы керек.',
     N'Рұқсатты объект бойынша таңдау үшін үлгі тақырыбының өрісінде «Құжат объектісі» рөлі болуы керек. Оны үлгі нұсқасының тақырып өрістерінде беріңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- REG:field-roles ── end of the section ──
