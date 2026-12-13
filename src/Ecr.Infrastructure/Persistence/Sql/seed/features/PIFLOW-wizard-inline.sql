-- PIFLOW:wizard-inline ── integ-pi-wizard-inline-create: «+ New stream» і «+ New registry» на кроці 3 майстра «Add PI data» (людина 13.12) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piWizard.newStream', N'en', N'+ New stream', 1),
    (N'piWizard.newStreamTitle', N'en', N'New stream', 1),
    (N'piWizard.newStreamHint', N'en', N'The stream reads the attributes from step 2: key, start, end, modified and values. Projects, rules and schedule can be added later on the stream page.', 1),
    (N'piWizard.newStreamName', N'en', N'Name', 1),
    (N'piWizard.newStreamCode', N'en', N'Code', 1),
    (N'piWizard.newStreamMethodology', N'en', N'Methodology', 1),
    (N'piWizard.newStreamMethodologyPick', N'en', N'Choose a methodology', 1),
    (N'piWizard.newStreamNoMethodology', N'en', N'No methodology found', 1),
    (N'piWizard.newStreamCreate', N'en', N'Create stream', 1),
    (N'piWizard.newRegistry', N'en', N'+ New registry', 1),
    (N'piWizard.newRegistryTitle', N'en', N'New registry', 1),
    (N'piWizard.newRegistryHint', N'en', N'The registry gets one field per attribute from step 2; the Key attribute becomes the key field. You can add fields later in the registry designer.', 1),
    (N'piWizard.newRegistryName', N'en', N'Name', 1),
    (N'piWizard.newRegistryCode', N'en', N'Code', 1),
    (N'piWizard.newRegistryCodeInvalid', N'en', N'Use Latin letters, digits and _; start with a letter; up to 64 characters.', 1),
    (N'piWizard.newRegistryFieldCode', N'en', N'Registry field', 1),
    (N'piWizard.newRegistryFieldType', N'en', N'Type', 1),
    (N'piWizard.newRegistryKeyField', N'en', N'{code} (key)', 1),
    (N'piWizard.newRegistryCreate', N'en', N'Create registry', 1),
    (N'piWizard.newRegistryReason', N'en', N'Created in the Add PI data wizard for {name}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piWizard.newStream', N'ru', N'+ Новый поток'),
    (N'piWizard.newStream', N'kz', N'+ Жаңа ағын'),
    (N'piWizard.newStreamTitle', N'ru', N'Новый поток'),
    (N'piWizard.newStreamTitle', N'kz', N'Жаңа ағын'),
    (N'piWizard.newStreamHint', N'ru', N'Поток читает атрибуты шага 2: ключ, начало, конец, изменение и значения. Проекты, правила и расписание можно добавить позже на странице потока.'),
    (N'piWizard.newStreamHint', N'kz', N'Ағын 2-қадамның атрибуттарын оқиды: кілт, басы, соңы, өзгеріс және мәндер. Жобаларды, ережелерді және кестені кейін ағын бетінде қосуға болады.'),
    (N'piWizard.newStreamName', N'ru', N'Название'),
    (N'piWizard.newStreamName', N'kz', N'Атауы'),
    (N'piWizard.newStreamCode', N'ru', N'Код'),
    (N'piWizard.newStreamCode', N'kz', N'Код'),
    (N'piWizard.newStreamMethodology', N'ru', N'Методология'),
    (N'piWizard.newStreamMethodology', N'kz', N'Әдістеме'),
    (N'piWizard.newStreamMethodologyPick', N'ru', N'Выберите методологию'),
    (N'piWizard.newStreamMethodologyPick', N'kz', N'Әдістемені таңдаңыз'),
    (N'piWizard.newStreamNoMethodology', N'ru', N'Методология не найдена'),
    (N'piWizard.newStreamNoMethodology', N'kz', N'Әдістеме табылмады'),
    (N'piWizard.newStreamCreate', N'ru', N'Создать поток'),
    (N'piWizard.newStreamCreate', N'kz', N'Ағынды құру'),
    (N'piWizard.newRegistry', N'ru', N'+ Новый справочник'),
    (N'piWizard.newRegistry', N'kz', N'+ Жаңа анықтамалық'),
    (N'piWizard.newRegistryTitle', N'ru', N'Новый справочник'),
    (N'piWizard.newRegistryTitle', N'kz', N'Жаңа анықтамалық'),
    (N'piWizard.newRegistryHint', N'ru', N'В справочнике будет по полю на каждый атрибут шага 2; атрибут Key станет ключевым полем. Поля можно добавить позже в конструкторе справочника.'),
    (N'piWizard.newRegistryHint', N'kz', N'Анықтамалықта 2-қадамның әр атрибутына бір өріс болады; Key атрибуты кілттік өріс болады. Өрістерді кейін анықтамалық конструкторында қосуға болады.'),
    (N'piWizard.newRegistryName', N'ru', N'Название'),
    (N'piWizard.newRegistryName', N'kz', N'Атауы'),
    (N'piWizard.newRegistryCode', N'ru', N'Код'),
    (N'piWizard.newRegistryCode', N'kz', N'Код'),
    (N'piWizard.newRegistryCodeInvalid', N'ru', N'Латинские буквы, цифры и _; первая — буква; до 64 символов.'),
    (N'piWizard.newRegistryCodeInvalid', N'kz', N'Латын әріптері, сандар және _; біріншісі — әріп; 64 таңбаға дейін.'),
    (N'piWizard.newRegistryFieldCode', N'ru', N'Поле справочника'),
    (N'piWizard.newRegistryFieldCode', N'kz', N'Анықтамалық өрісі'),
    (N'piWizard.newRegistryFieldType', N'ru', N'Тип'),
    (N'piWizard.newRegistryFieldType', N'kz', N'Түрі'),
    (N'piWizard.newRegistryKeyField', N'ru', N'{code} (ключ)'),
    (N'piWizard.newRegistryKeyField', N'kz', N'{code} (кілт)'),
    (N'piWizard.newRegistryCreate', N'ru', N'Создать справочник'),
    (N'piWizard.newRegistryCreate', N'kz', N'Анықтамалықты құру'),
    (N'piWizard.newRegistryReason', N'ru', N'Создан в мастере «Добавить данные PI» для {name}'),
    (N'piWizard.newRegistryReason', N'kz', N'«PI деректерін қосу» шеберінде {name} үшін құрылды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIFLOW:wizard-inline ── кінець секції ──
