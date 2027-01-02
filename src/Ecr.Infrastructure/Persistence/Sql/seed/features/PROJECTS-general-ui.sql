-- PROJECTS:general-ui ── ✎ project-general-ui (18.12, макет docs/design/hybrid/project-settings): вкладка General проєкту — групи компактних рядків; ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.general.about', N'ru', N'О настройке «{name}»'),
    (N'projects.general.change', N'ru', N'Изменить…'),
    (N'projects.general.edit', N'ru', N'Изменить…'),
    (N'projects.general.manage', N'ru', N'Управление…'),
    (N'projects.general.group.periods', N'ru', N'Периоды'),
    (N'projects.general.group.closePolicy', N'ru', N'Политика закрытия'),
    (N'projects.general.group.yearEnd', N'ru', N'Конец года'),
    (N'projects.general.group.zoneArchive', N'ru', N'Часовой пояс и архив'),
    (N'projects.general.group.piData', N'ru', N'Данные PI'),
    (N'projects.general.windowDefault', N'ru', N'Системное значение окна'),
    (N'projects.general.windowDefaultValue', N'ru', N'Дни «Как в системе» и повторное открытие периодов'),
    (N'projects.general.allProjects', N'ru', N'Все проекты'),
    (N'projects.general.on', N'ru', N'Включено'),
    (N'projects.general.off', N'ru', N'Выключено'),
    (N'projects.general.policiesValue', N'ru', N'Сроки открытия, льготы и жёсткого закрытия по шаблонам'),
    (N'projects.general.recipients', N'ru', N'Получатели уведомлений'),
    (N'projects.general.recipientsCount', N'ru', N'Получателей: {count}'),
    (N'projects.general.recipientsEdit', N'ru', N'Изменить получателей уведомлений…'),
    (N'projects.general.rolloverDefault', N'ru', N'Системное значение перехода года'),
    (N'projects.general.rolloverDefaultValue', N'ru', N'Переключатель, дни, напоминание и получатели по умолчанию'),
    (N'projects.general.windowSystem', N'ru', N'Система: {days} дн.'),
    (N'projects.general.archive', N'ru', N'Настройки архива'),
    (N'projects.general.archiveValue', N'ru', N'Автопометка и ночной перенос'),
    (N'projects.general.about', N'kz', N'«{name}» баптауы туралы'),
    (N'projects.general.change', N'kz', N'Өзгерту…'),
    (N'projects.general.edit', N'kz', N'Өзгерту…'),
    (N'projects.general.manage', N'kz', N'Басқару…'),
    (N'projects.general.group.periods', N'kz', N'Кезеңдер'),
    (N'projects.general.group.closePolicy', N'kz', N'Жабу саясаты'),
    (N'projects.general.group.yearEnd', N'kz', N'Жыл соңы'),
    (N'projects.general.group.zoneArchive', N'kz', N'Уақыт белдеуі және мұрағат'),
    (N'projects.general.group.piData', N'kz', N'PI деректері'),
    (N'projects.general.windowDefault', N'kz', N'Терезенің жүйелік мәні'),
    (N'projects.general.windowDefaultValue', N'kz', N'«Жүйедегідей» күндер және кезеңдерді қайта ашу'),
    (N'projects.general.allProjects', N'kz', N'Барлық жобалар'),
    (N'projects.general.on', N'kz', N'Қосулы'),
    (N'projects.general.off', N'kz', N'Өшірулі'),
    (N'projects.general.policiesValue', N'kz', N'Үлгілер бойынша ашу, жеңілдік және қатаң жабу мерзімдері'),
    (N'projects.general.recipients', N'kz', N'Хабарлама алушылар'),
    (N'projects.general.recipientsCount', N'kz', N'Алушылар: {count}'),
    (N'projects.general.recipientsEdit', N'kz', N'Хабарлама алушыларды өзгерту…'),
    (N'projects.general.rolloverDefault', N'kz', N'Жыл ауысуының жүйелік мәні'),
    (N'projects.general.rolloverDefaultValue', N'kz', N'Қосқыш, күндер, еске салу және әдепкі алушылар'),
    (N'projects.general.windowSystem', N'kz', N'Жүйе: {days} күн'),
    (N'projects.general.archive', N'kz', N'Мұрағат баптаулары'),
    (N'projects.general.archiveValue', N'kz', N'Автоматты белгілеу және түнгі көшіру')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:general-ui ── кінець секції ──
-- PROJECTS:general-ui ── en: вкладка General проєкту — групи компактних рядків ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.general.about', N'en', N'About “{name}”', 1),
    (N'projects.general.change', N'en', N'Change…', 1),
    (N'projects.general.edit', N'en', N'Edit…', 1),
    (N'projects.general.manage', N'en', N'Manage…', 1),
    (N'projects.general.group.periods', N'en', N'Periods', 1),
    (N'projects.general.group.closePolicy', N'en', N'Close policy', 1),
    (N'projects.general.group.yearEnd', N'en', N'Year end', 1),
    (N'projects.general.group.zoneArchive', N'en', N'Time zone and archive', 1),
    (N'projects.general.group.piData', N'en', N'PI data', 1),
    (N'projects.general.windowDefault', N'en', N'Window system default', 1),
    (N'projects.general.windowDefaultValue', N'en', N'Days “As in the system” and reopening of closed periods', 1),
    (N'projects.general.allProjects', N'en', N'All projects', 1),
    (N'projects.general.on', N'en', N'On', 1),
    (N'projects.general.off', N'en', N'Off', 1),
    (N'projects.general.policiesValue', N'en', N'Open, grace and hard-close offsets per template', 1),
    (N'projects.general.recipients', N'en', N'Rollover recipients', 1),
    (N'projects.general.recipientsCount', N'en', N'Recipients: {count}', 1),
    (N'projects.general.recipientsEdit', N'en', N'Edit rollover recipients…', 1),
    (N'projects.general.rolloverDefault', N'en', N'Rollover system default', 1),
    (N'projects.general.rolloverDefaultValue', N'en', N'Switch, days, reminder and default recipients', 1),
    (N'projects.general.windowSystem', N'en', N'System: {days} {days|day|days}', 1),
    (N'projects.general.archive', N'en', N'Archive settings', 1),
    (N'projects.general.archiveValue', N'en', N'Auto-marking and nightly transfer', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PROJECTS:general-ui ── кінець секції ──
-- PROJECTS:general-ui ── прибрані ключі: підпис «Project year» зник разом із таблицею розділу «Project window» (рік тепер значення рядка) ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'projects.window.year', N'en', N'Project year'),
    (N'projects.window.year', N'ru', N'Год проекта'),
    (N'projects.window.year', N'kz', N'Жоба жылы')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- PROJECTS:general-ui ── кінець секції ──
