-- PROJECTS:rollover-notify ── ✎ project-window (етап 6, §9): листи переходу року, отримувачі, пошук користувачів, черга без пошти ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.projectRolloverCreated.subject',        N'en', N'ECR: next-year project {code} created as a draft', 1),
    (N'notifications.projectRolloverCreated.body',           N'en', N'A draft of the next-year project {code} ({year}) was created automatically from project {predecessor}. Check its templates, approval routes and stream bindings and activate it before January 1, {year}.{templateNote} Open the project: {link}', 1),
    (N'notifications.projectRolloverCreated.newerTemplates', N'en', N' A newer published version exists for templates: {templates}. The draft keeps the versions of the previous year; if you switch to a newer version, grant write and approval access for it again.', 1),
    (N'notifications.projectRolloverReminder.subject',       N'en', N'ECR: next-year project {code} is not activated yet', 1),
    (N'notifications.projectRolloverReminder.body',          N'en', N'The next-year project {code} ({year}), created from project {predecessor}, is still a draft. Activate it before January 1, {year}: until then the data of {year} has no active project. Open the project: {link}', 1),
    (N'notifications.projectRolloverUnowned.subject',        N'en', N'ECR: PI data for {year} has no active project', 1),
    (N'notifications.projectRolloverUnowned.body',           N'en', N'{rows} rows of PI streams bound to project {predecessor} fall into {year}, but there is no active project for {year}: the next-year project is missing or still a draft. The rows are stored but not counted. Create or activate the next-year project: {link}', 1),
    (N'err.ECR-REQ-0422.rolloverRecipientsTooMany',          N'en', N'Up to {max} recipients can be listed.', 1),
    (N'err.ECR-REQ-0422.rolloverRecipientInvalid',           N'en', N'Each recipient is either a user or a role.', 1),
    (N'err.ECR-REQ-0422.rolloverRecipientNoChannel',         N'en', N'Choose at least one channel for each recipient: email or My tasks.', 1),
    (N'err.ECR-REQ-0422.rolloverRecipientUnknown',           N'en', N'Recipient {recipient} does not exist. Reload the page and choose again.', 1),
    (N'err.ECR-REQ-0422.userSearchLimit',                    N'en', N'The number of users to find must be between 1 and {max}.', 1),
    (N'projectRollover.recipients.title',                    N'en', N'Year rollover notifications', 1),
    (N'projectRollover.recipients.hint',                     N'en', N'Who is told that the next-year draft was created, that it is still not activated, and that PI data has no active project. An empty list means the system defaults; if there are none, the project owner, and without an owner, the roles that manage projects.', 1),
    (N'projectRollover.recipients.defaultsHint',             N'en', N'Recipients for projects without their own list. An empty list means the project owner, and without an owner, the roles that manage projects.', 1),
    (N'projectRollover.recipients.empty',                    N'en', N'No own recipients: the system defaults apply.', 1),
    (N'projectRollover.recipients.emptyDefaults',            N'en', N'No system defaults: the project owner is notified.', 1),
    (N'projectRollover.recipients.user',                     N'en', N'User', 1),
    (N'projectRollover.recipients.role',                     N'en', N'Role', 1),
    (N'projectRollover.recipients.recipient',                N'en', N'Recipient', 1),
    (N'projectRollover.recipients.channelEmail',             N'en', N'Email', 1),
    (N'projectRollover.recipients.channelMyTasks',           N'en', N'My tasks', 1),
    (N'projectRollover.recipients.remove',                   N'en', N'Remove {name}', 1),
    (N'projectRollover.recipients.addUser',                  N'en', N'Add a user', 1),
    (N'projectRollover.recipients.addUserPlaceholder',       N'en', N'Find by name or login', 1),
    (N'projectRollover.recipients.usersUnavailable',         N'en', N'Choosing users requires the right to manage users or projects; roles can still be chosen.', 1),
    (N'projectRollover.recipients.noEmail',                  N'en', N'no email address: no letters', 1),
    (N'projectRollover.recipients.inactive',                 N'en', N'inactive: not notified', 1),
    (N'projectRollover.recipients.save',                     N'en', N'Save recipients', 1),
    (N'projectRollover.recipients.saved',                    N'en', N'Recipients saved', 1),
    (N'projectRollover.recipients.effective',                N'en', N'Notified now', 1),
    (N'projectRollover.recipients.effectiveNone',            N'en', N'Nobody: there is no owner and no active user holds a role that manages projects.', 1),
    (N'projectRollover.recipients.source.project',           N'en', N'from the project list', 1),
    (N'projectRollover.recipients.source.system',            N'en', N'from the system defaults', 1),
    (N'projectRollover.recipients.source.owner',             N'en', N'the project owner', 1),
    (N'projectRollover.recipients.source.manageRole',        N'en', N'roles that manage projects', 1),
    (N'projectRollover.recipients.mailNotConfigured',        N'en', N'Mail is not configured: letters wait in the queue and are sent once SMTP is set up.', 1),
    (N'smtp.queuedWaiting',                                  N'en', N'Letters waiting in the queue: {count}. Mail is not configured, so they are kept and sent once SMTP is set up.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.projectRolloverCreated.subject',        N'ru', N'ECR: проект следующего года {code} создан черновиком'),
    (N'notifications.projectRolloverCreated.subject',        N'kz', N'ECR: келесі жылдың {code} жобасы жоба нұсқасы ретінде құрылды'),
    (N'notifications.projectRolloverCreated.body',           N'ru', N'Из проекта {predecessor} автоматически создан черновик проекта следующего года {code} ({year}). Проверьте его шаблоны, маршруты согласования и привязки потоков и активируйте его до 1 января {year}.{templateNote} Открыть проект: {link}'),
    (N'notifications.projectRolloverCreated.body',           N'kz', N'{predecessor} жобасынан келесі жылдың {code} ({year}) жобасының нұсқасы автоматты түрде құрылды. Оның үлгілерін, келісу маршруттарын және ағын байланыстарын тексеріп, {year} жылғы 1 қаңтарға дейін іске қосыңыз.{templateNote} Жобаны ашу: {link}'),
    (N'notifications.projectRolloverCreated.newerTemplates', N'ru', N' Для шаблонов есть более новая опубликованная версия: {templates}. Черновик оставляет версии прошлого года; при переходе на новую версию права на запись и согласование для неё нужно выдать заново.'),
    (N'notifications.projectRolloverCreated.newerTemplates', N'kz', N' Үлгілердің жаңарақ жарияланған нұсқасы бар: {templates}. Нұсқа өткен жылдың нұсқаларын сақтайды; жаңа нұсқаға ауысқанда оған жазу және келісу құқықтарын қайта беру керек.'),
    (N'notifications.projectRolloverReminder.subject',       N'ru', N'ECR: проект следующего года {code} ещё не активирован'),
    (N'notifications.projectRolloverReminder.subject',       N'kz', N'ECR: келесі жылдың {code} жобасы әлі іске қосылмаған'),
    (N'notifications.projectRolloverReminder.body',          N'ru', N'Проект следующего года {code} ({year}), созданный из проекта {predecessor}, всё ещё черновик. Активируйте его до 1 января {year}: до этого у данных {year} года нет активного проекта. Открыть проект: {link}'),
    (N'notifications.projectRolloverReminder.body',          N'kz', N'{predecessor} жобасынан құрылған келесі жылдың {code} ({year}) жобасы әлі нұсқа күйінде. Оны {year} жылғы 1 қаңтарға дейін іске қосыңыз: оған дейін {year} жылғы деректердің белсенді жобасы жоқ. Жобаны ашу: {link}'),
    (N'notifications.projectRolloverUnowned.subject',        N'ru', N'ECR: у данных PI за {year} нет активного проекта'),
    (N'notifications.projectRolloverUnowned.subject',        N'kz', N'ECR: {year} жылғы PI деректерінің белсенді жобасы жоқ'),
    (N'notifications.projectRolloverUnowned.body',           N'ru', N'{rows} строк потоков PI, привязанных к проекту {predecessor}, относятся к {year} году, но активного проекта на {year} год нет: проекта следующего года нет или он ещё черновик. Строки хранятся, но не учитываются. Создайте или активируйте проект следующего года: {link}'),
    (N'notifications.projectRolloverUnowned.body',           N'kz', N'{predecessor} жобасына байланған PI ағындарының {rows} жолы {year} жылға жатады, бірақ {year} жылға белсенді жоба жоқ: келесі жылдың жобасы жоқ немесе ол әлі нұсқа. Жолдар сақталады, бірақ есептелмейді. Келесі жылдың жобасын құрыңыз немесе іске қосыңыз: {link}'),
    (N'err.ECR-REQ-0422.rolloverRecipientsTooMany',          N'ru', N'Получателей можно указать не больше {max}.'),
    (N'err.ECR-REQ-0422.rolloverRecipientsTooMany',          N'kz', N'Алушыларды {max}-ден артық көрсетуге болмайды.'),
    (N'err.ECR-REQ-0422.rolloverRecipientInvalid',           N'ru', N'Каждый получатель — либо пользователь, либо роль.'),
    (N'err.ECR-REQ-0422.rolloverRecipientInvalid',           N'kz', N'Әр алушы — не пайдаланушы, не рөл.'),
    (N'err.ECR-REQ-0422.rolloverRecipientNoChannel',         N'ru', N'Выберите для каждого получателя хотя бы один канал: почту или «Мои задачи».'),
    (N'err.ECR-REQ-0422.rolloverRecipientNoChannel',         N'kz', N'Әр алушы үшін кемінде бір арнаны таңдаңыз: пошта немесе «Менің тапсырмаларым».'),
    (N'err.ECR-REQ-0422.rolloverRecipientUnknown',           N'ru', N'Получателя {recipient} нет. Обновите страницу и выберите заново.'),
    (N'err.ECR-REQ-0422.rolloverRecipientUnknown',           N'kz', N'{recipient} алушысы жоқ. Бетті жаңартып, қайта таңдаңыз.'),
    (N'err.ECR-REQ-0422.userSearchLimit',                    N'ru', N'Число пользователей для поиска — от 1 до {max}.'),
    (N'err.ECR-REQ-0422.userSearchLimit',                    N'kz', N'Іздеуге арналған пайдаланушылар саны — 1 мен {max} аралығында.'),
    (N'projectRollover.recipients.title',                    N'ru', N'Уведомления о переходе года'),
    (N'projectRollover.recipients.title',                    N'kz', N'Жыл ауысуы туралы хабарламалар'),
    (N'projectRollover.recipients.hint',                     N'ru', N'Кому сообщать, что черновик следующего года создан, что он ещё не активирован и что у данных PI нет активного проекта. Пустой список — системные получатели по умолчанию; если их нет — владелец проекта, а без владельца — роли, управляющие проектами.'),
    (N'projectRollover.recipients.hint',                     N'kz', N'Келесі жылдың нұсқасы құрылғанын, әлі іске қосылмағанын және PI деректерінің белсенді жобасы жоқ екенін кімге хабарлау керек. Бос тізім — жүйелік әдепкі алушылар; олар болмаса — жоба иесі, ал иесі жоқ болса — жобаларды басқаратын рөлдер.'),
    (N'projectRollover.recipients.defaultsHint',             N'ru', N'Получатели для проектов без собственного списка. Пустой список — владелец проекта, а без владельца — роли, управляющие проектами.'),
    (N'projectRollover.recipients.defaultsHint',             N'kz', N'Өз тізімі жоқ жобаларға арналған алушылар. Бос тізім — жоба иесі, ал иесі жоқ болса — жобаларды басқаратын рөлдер.'),
    (N'projectRollover.recipients.empty',                    N'ru', N'Своих получателей нет: действуют системные по умолчанию.'),
    (N'projectRollover.recipients.empty',                    N'kz', N'Өз алушылары жоқ: жүйелік әдепкілер қолданылады.'),
    (N'projectRollover.recipients.emptyDefaults',            N'ru', N'Системных получателей нет: уведомляется владелец проекта.'),
    (N'projectRollover.recipients.emptyDefaults',            N'kz', N'Жүйелік алушылар жоқ: жоба иесіне хабарланады.'),
    (N'projectRollover.recipients.user',                     N'ru', N'Пользователь'),
    (N'projectRollover.recipients.user',                     N'kz', N'Пайдаланушы'),
    (N'projectRollover.recipients.role',                     N'ru', N'Роль'),
    (N'projectRollover.recipients.role',                     N'kz', N'Рөл'),
    (N'projectRollover.recipients.recipient',                N'ru', N'Получатель'),
    (N'projectRollover.recipients.recipient',                N'kz', N'Алушы'),
    (N'projectRollover.recipients.channelEmail',             N'ru', N'Почта'),
    (N'projectRollover.recipients.channelEmail',             N'kz', N'Пошта'),
    (N'projectRollover.recipients.channelMyTasks',           N'ru', N'Мои задачи'),
    (N'projectRollover.recipients.channelMyTasks',           N'kz', N'Менің тапсырмаларым'),
    (N'projectRollover.recipients.remove',                   N'ru', N'Убрать {name}'),
    (N'projectRollover.recipients.remove',                   N'kz', N'{name} алып тастау'),
    (N'projectRollover.recipients.addUser',                  N'ru', N'Добавить пользователя'),
    (N'projectRollover.recipients.addUser',                  N'kz', N'Пайдаланушы қосу'),
    (N'projectRollover.recipients.addUserPlaceholder',       N'ru', N'Поиск по имени или логину'),
    (N'projectRollover.recipients.addUserPlaceholder',       N'kz', N'Аты немесе логині бойынша іздеу'),
    (N'projectRollover.recipients.usersUnavailable',         N'ru', N'Для выбора пользователей нужно право управления пользователями или проектами; роли выбрать можно.'),
    (N'projectRollover.recipients.usersUnavailable',         N'kz', N'Пайдаланушыларды таңдау үшін пайдаланушыларды немесе жобаларды басқару құқығы керек; рөлдерді таңдауға болады.'),
    (N'projectRollover.recipients.noEmail',                  N'ru', N'нет адреса почты: писем не будет'),
    (N'projectRollover.recipients.noEmail',                  N'kz', N'пошта мекенжайы жоқ: хаттар болмайды'),
    (N'projectRollover.recipients.inactive',                 N'ru', N'неактивен: не уведомляется'),
    (N'projectRollover.recipients.inactive',                 N'kz', N'белсенді емес: хабарланбайды'),
    (N'projectRollover.recipients.save',                     N'ru', N'Сохранить получателей'),
    (N'projectRollover.recipients.save',                     N'kz', N'Алушыларды сақтау'),
    (N'projectRollover.recipients.saved',                    N'ru', N'Получатели сохранены'),
    (N'projectRollover.recipients.saved',                    N'kz', N'Алушылар сақталды'),
    (N'projectRollover.recipients.effective',                N'ru', N'Уведомляются сейчас'),
    (N'projectRollover.recipients.effective',                N'kz', N'Қазір хабарланады'),
    (N'projectRollover.recipients.effectiveNone',            N'ru', N'Никто: владельца нет, и ни у одного активного пользователя нет роли, управляющей проектами.'),
    (N'projectRollover.recipients.effectiveNone',            N'kz', N'Ешкім: иесі жоқ және бірде-бір белсенді пайдаланушыда жобаларды басқаратын рөл жоқ.'),
    (N'projectRollover.recipients.source.project',           N'ru', N'из списка проекта'),
    (N'projectRollover.recipients.source.project',           N'kz', N'жоба тізімінен'),
    (N'projectRollover.recipients.source.system',            N'ru', N'из системных по умолчанию'),
    (N'projectRollover.recipients.source.system',            N'kz', N'жүйелік әдепкілерден'),
    (N'projectRollover.recipients.source.owner',             N'ru', N'владелец проекта'),
    (N'projectRollover.recipients.source.owner',             N'kz', N'жоба иесі'),
    (N'projectRollover.recipients.source.manageRole',        N'ru', N'роли, управляющие проектами'),
    (N'projectRollover.recipients.source.manageRole',        N'kz', N'жобаларды басқаратын рөлдер'),
    (N'projectRollover.recipients.mailNotConfigured',        N'ru', N'Почта не настроена: письма ждут в очереди и уйдут, когда SMTP будет настроен.'),
    (N'projectRollover.recipients.mailNotConfigured',        N'kz', N'Пошта бапталмаған: хаттар кезекте күтеді және SMTP бапталғанда жіберіледі.'),
    (N'smtp.queuedWaiting',                                  N'ru', N'Писем в очереди: {count}. Почта не настроена, поэтому они хранятся и уйдут, когда SMTP будет настроен.'),
    (N'smtp.queuedWaiting',                                  N'kz', N'Кезектегі хаттар: {count}. Пошта бапталмаған, сондықтан олар сақталады және SMTP бапталғанда жіберіледі.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- ✎ 15.12: пояснення рядка переходу року (doc.ProjectRollover.Message) — ключем каталогу (ProjectRolloverMessage); en-тексти
-- збігаються з англійськими запасними текстами сервера (ProjectRolloverMessage.Fallbacks).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.rollover.message.streamBindingsSkipped', N'en', N'Stream bindings not copied (one stream - one object rule): {streams}', 1),
    (N'projects.rollover.message.sourceProjectsSkipped', N'en', N'Source-project records for the new year already present (unchanged): {sources}', 1),
    (N'projects.rollover.message.bothSkipped',           N'en', N'Stream bindings not copied (one stream - one object rule): {streams}; Source-project records for the new year already present (unchanged): {sources}', 1),
    (N'projects.rollover.message.manualExists',          N'en', N'A next-year project already exists (created manually)', 1),
    (N'projects.rollover.message.codeTaken',             N'en', N'Code {code} is already in use: the next-year project seems to exist', 1),
    (N'projects.rollover.message.codeInvalid',           N'en', N'Code {code} does not follow the project code rule', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.rollover.message.streamBindingsSkipped', N'ru', N'Привязки потоков не перенесены (правило «один поток — один объект»): {streams}'),
    (N'projects.rollover.message.streamBindingsSkipped', N'kz', N'Ағын байланыстары көшірілмеді («бір ағын — бір объект» ережесі): {streams}'),
    (N'projects.rollover.message.sourceProjectsSkipped', N'ru', N'Записи «проект-источник» на новый год уже были (не изменены): {sources}'),
    (N'projects.rollover.message.sourceProjectsSkipped', N'kz', N'Жаңа жылға «дереккөз-жоба» жазбалары бұрыннан бар (өзгертілмеді): {sources}'),
    (N'projects.rollover.message.bothSkipped',           N'ru', N'Привязки потоков не перенесены (правило «один поток — один объект»): {streams}; записи «проект-источник» на новый год уже были (не изменены): {sources}'),
    (N'projects.rollover.message.bothSkipped',           N'kz', N'Ағын байланыстары көшірілмеді («бір ағын — бір объект» ережесі): {streams}; жаңа жылға «дереккөз-жоба» жазбалары бұрыннан бар (өзгертілмеді): {sources}'),
    (N'projects.rollover.message.manualExists',          N'ru', N'Проект следующего года уже есть (создан вручную)'),
    (N'projects.rollover.message.manualExists',          N'kz', N'Келесі жылдың жобасы бұрыннан бар (қолмен құрылған)'),
    (N'projects.rollover.message.codeTaken',             N'ru', N'Код {code} уже занят: похоже, проект следующего года уже есть'),
    (N'projects.rollover.message.codeTaken',             N'kz', N'{code} коды бос емес: келесі жылдың жобасы бұрыннан бар сияқты'),
    (N'projects.rollover.message.codeInvalid',           N'ru', N'Код {code} не соответствует правилу кода проекта'),
    (N'projects.rollover.message.codeInvalid',           N'kz', N'{code} коды жоба кодының ережесіне сәйкес емес')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:rollover-notify ── кінець секції ──
