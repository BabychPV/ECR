-- PIB:binding-next ── ru/kz: integ-pi-binding-next — повне зняття прив'язок, таблиці Q-17, групи, «N днів»; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0409.mappingHasBindingHistory', N'ru', N'Сопоставление поля «{sourceField}» объясняет значения {bindings} снятых привязок в документах: приостановите его вместо удаления.'),
    (N'err.ECR-INT-0409.mappingHasBindingHistory', N'kz', N'«{sourceField}» өрісінің сәйкестендіруі құжаттардағы алынып тасталған {bindings} байланыстың мәндерін түсіндіреді: оны жоюдың орнына тоқтатыңыз.'),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'ru', N'Привязка к PI недоступна для этой таблицы'),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'kz', N'Бұл кесте үшін PI-ге байланыстыру қолжетімсіз'),
    (N'err.ECR-INT-0422.cellWindow.daysBeforeEndOutOfRange', N'ru', N'«Дней до конца месяца» = {days}: допустимо от 1 до {max}.'),
    (N'err.ECR-INT-0422.cellWindow.daysBeforeEndOutOfRange', N'kz', N'«Ай соңына дейінгі күндер» = {days}: 1-ден {max}-ге дейін рұқсат етіледі.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.projects', N'ru', N'Черновик {version} нельзя отбросить: его используют проекты.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.projects', N'kz', N'{version} нобайын алып тастауға болмайды: оны жобалар пайдаланады.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.documents', N'ru', N'Черновик {version} нельзя отбросить: в документах по нему уже есть данные.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.documents', N'kz', N'{version} нобайын алып тастауға болмайды: ол бойынша құжаттарда деректер бар.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.clone', N'ru', N'Черновик {version} нельзя отбросить: от него создана другая версия.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.clone', N'kz', N'{version} нобайын алып тастауға болмайды: одан басқа нұсқа жасалған.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.mappings', N'ru', N'Черновик {version} нельзя отбросить: на его столбцы указывают сопоставления источников данных. Удалите или перенесите их на странице источников.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.mappings', N'kz', N'{version} нобайын алып тастауға болмайды: оның бағандарына деректер көздерінің сәйкестендірулері сілтейді. Оларды дереккөздер бетінде жойыңыз немесе ауыстырыңыз.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.structure', N'ru', N'Черновик {version} нельзя отбросить: на его структуру ссылаются другие версии шаблонов или методики.'),
    (N'err.ECR-TMPL-0409.discardUsedBy.structure', N'kz', N'{version} нобайын алып тастауға болмайды: оның құрылымына басқа үлгі нұсқалары немесе әдістемелер сілтейді.'),
    (N'piBinding.routedTable', N'ru', N'Таблица «{table}» распределяет месяцы по своим периодам (годовая раскладка): привязка ячеек к PI здесь пока не поддерживается.'),
    (N'piBinding.routedTable', N'kz', N'«{table}» кестесі айларды өз кезеңдеріне бөледі (жылдық орналасу): мұнда ұяшықтарды PI-ге байланыстыру әзірге қолдау көрсетілмейді.'),
    (N'piBinding.col.months', N'ru', N'Месяцы'),
    (N'piBinding.col.months', N'kz', N'Айлар'),
    (N'piBinding.group.show', N'ru', N'По месяцам ({count})'),
    (N'piBinding.group.show', N'kz', N'Айлар бойынша ({count})'),
    (N'piBinding.group.hide', N'ru', N'Свернуть'),
    (N'piBinding.group.hide', N'kz', N'Жию'),
    (N'piBinding.group.removeAll', N'ru', N'Снять все'),
    (N'piBinding.group.removeAll', N'kz', N'Барлығын алып тастау'),
    (N'piBinding.removeGroupTitle', N'ru', N'Снять привязки строки «{row}» ({months})?'),
    (N'piBinding.removeGroupTitle', N'kz', N'«{row}» жолының байланыстарын ({months}) алып тастау керек пе?'),
    (N'piBinding.window.daysBeforeEndHint', N'ru', N'От 1 до {max}; 1 — последний день месяца.'),
    (N'piBinding.window.daysBeforeEndHint', N'kz', N'1-ден {max}-ге дейін; 1 — айдың соңғы күні.'),
    (N'piBinding.window.daysBeforeEndRange', N'ru', N'Введите целое число от 1 до {max}.'),
    (N'piBinding.window.daysBeforeEndRange', N'kz', N'1-ден {max}-ге дейінгі бүтін санды енгізіңіз.'),
    (N'err.ECR-TMPL-0409.discardCollectedNoSourceColumn', N'ru', N'Черновик {version} нельзя отбросить: по тегу «{tag}» уже собраны данные PI, а в версии, из которой создан черновик, нет столбца «{column}» с той же единицей — перенести сопоставление некуда. Чтобы данные не потерялись, опубликуйте черновик вместо отбрасывания.'),
    (N'err.ECR-TMPL-0409.discardCollectedNoSourceColumn', N'kz', N'{version} нобайын алып тастауға болмайды: «{tag}» тегі бойынша PI деректері жиналған, ал нобай жасалған нұсқада бірлігі бірдей «{column}» бағаны жоқ — сәйкестендіруді көшіретін жер жоқ. Деректер жоғалмауы үшін нобайды алып тастаудың орнына жариялаңыз.'),
    (N'integrationAudit.fieldMapRepointed', N'ru', N'Сопоставление поля «{field}» перенесено на столбец исходной версии при отбрасывании черновика {version}.'),
    (N'integrationAudit.fieldMapRepointed', N'kz', N'«{field}» өрісінің сәйкестендіруі {version} нобайын алып тастағанда бастапқы нұсқаның бағанына көшірілді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:binding-next ── кінець секції ──
-- PIB:binding-next ── en: ru/kz — порцією PIB:binding-next вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0409.mappingHasBindingHistory', N'en', N'The mapping of field "{sourceField}" explains values of {bindings} removed cell bindings in documents: pause it instead of deleting.', 1),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'en', N'Binding to PI is not available for this table', 1),
    (N'err.ECR-INT-0422.cellWindow.daysBeforeEndOutOfRange', N'en', N'"Days before month end" = {days}: allowed 1 to {max}.', 1),
    (N'err.ECR-TMPL-0409.discardUsedBy.projects', N'en', N'Draft {version} cannot be discarded: projects use it.', 1),
    (N'err.ECR-TMPL-0409.discardUsedBy.documents', N'en', N'Draft {version} cannot be discarded: documents already hold data in it.', 1),
    (N'err.ECR-TMPL-0409.discardUsedBy.clone', N'en', N'Draft {version} cannot be discarded: another version was created from it.', 1),
    (N'err.ECR-TMPL-0409.discardUsedBy.mappings', N'en', N'Draft {version} cannot be discarded: data source mappings point to its columns. Remove or move them on the Sources page.', 1),
    (N'err.ECR-TMPL-0409.discardUsedBy.structure', N'en', N'Draft {version} cannot be discarded: other template versions or methodologies refer to its structure.', 1),
    (N'piBinding.routedTable', N'en', N'The table "{table}" routes months to their own periods (year layout): binding cells to PI is not supported here yet.', 1),
    (N'piBinding.col.months', N'en', N'Months', 1),
    (N'piBinding.group.show', N'en', N'By month ({count})', 1),
    (N'piBinding.group.hide', N'en', N'Collapse', 1),
    (N'piBinding.group.removeAll', N'en', N'Remove all', 1),
    (N'piBinding.removeGroupTitle', N'en', N'Remove the bindings of row "{row}" ({months})?', 1),
    (N'piBinding.window.daysBeforeEndHint', N'en', N'1 to {max}; 1 is the last day of the month.', 1),
    (N'piBinding.window.daysBeforeEndRange', N'en', N'Enter a whole number from 1 to {max}.', 1),
    (N'err.ECR-TMPL-0409.discardCollectedNoSourceColumn', N'en', N'Draft {version} cannot be discarded: PI data has already been collected for tag "{tag}", and the version it was created from has no column "{column}" with the same unit to move the mapping to. To keep the data, publish the draft instead of discarding it.', 1),
    (N'integrationAudit.fieldMapRepointed', N'en', N'Field mapping "{field}" was moved to the source version column when draft {version} was discarded.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:binding-next ── кінець секції ──

-- PIB:binding-next ── прибрані ключі: відмова «відкинути чернетку» показувала сирі назви таблиць SQL ({usages}); замінено на
-- err.ECR-TMPL-0409.discardUsedBy.* ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'err.ECR-TMPL-0409.discardVersionInUse', N'en', N'Draft {version} cannot be discarded: it is referenced by {usages}.'),
    (N'err.ECR-TMPL-0409.discardVersionInUse', N'ru', N'Черновик {version} нельзя отбросить: на него ссылаются {usages}.'),
    (N'err.ECR-TMPL-0409.discardVersionInUse', N'kz', N'{version} нобайын алып тастауға болмайды: оған {usages} сілтейді.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- PIB:binding-next ── кінець секції ──
