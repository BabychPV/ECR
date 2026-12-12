-- ADMPOL:admin-polish ── fx-admin-polish (UI-прохід 06.12, B-10…B-17, C-10, LOW): тексти адмін-екранів; власна файл-порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'version.publishNoSheets', N'ru', N'Сначала добавьте хотя бы один лист: в версии без листов публиковать нечего.'),
    (N'version.publishNoSheets', N'kz', N'Алдымен кемінде бір парақ қосыңыз: парағы жоқ нұсқада жариялайтын ештеңе жоқ.'),
    (N'templates.versionCreatedEmpty', N'ru', N'Версия создана.'),
    (N'templates.versionCreatedEmpty', N'kz', N'Нұсқа жасалды.'),
    (N'sheets.editTitle', N'ru', N'Изменить лист'),
    (N'sheets.editTitle', N'kz', N'Парақты өзгерту'),
    (N'tableDef.editTitle', N'ru', N'Изменить таблицу'),
    (N'tableDef.editTitle', N'kz', N'Кестені өзгерту'),
    (N'columns.editTitle', N'ru', N'Изменить колонку'),
    (N'columns.editTitle', N'kz', N'Бағанды өзгерту'),
    (N'headerFields.editTitle', N'ru', N'Изменить поле шапки'),
    (N'headerFields.editTitle', N'kz', N'Тақырып өрісін өзгерту'),
    (N'rows.editTitle', N'ru', N'Изменить строку'),
    (N'rows.editTitle', N'kz', N'Жолды өзгерту'),
    (N'methodologies.moreActions', N'ru', N'Ещё'),
    (N'methodologies.moreActions', N'kz', N'Тағы'),
    (N'methodologies.mode.badge.Legacy', N'ru', N'Как в прежней системе'),
    (N'methodologies.mode.badge.Legacy', N'kz', N'Бұрынғы жүйедегідей'),
    (N'methodologies.mode.badge.Strict', N'ru', N'Строгая арифметика'),
    (N'methodologies.mode.badge.Strict', N'kz', N'Қатаң арифметика'),
    (N'methodologies.kind.DataDriven', N'ru', N'Считает по данным'),
    (N'methodologies.kind.DataDriven', N'kz', N'Деректер бойынша есептейді'),
    (N'methodologies.kind.Bespoke', N'ru', N'Отдельный модуль'),
    (N'methodologies.kind.Bespoke', N'kz', N'Жеке модуль'),
    (N'methodologies.kind.Library', N'ru', N'Библиотека формул'),
    (N'methodologies.kind.Library', N'kz', N'Формулалар кітапханасы'),
    (N'dependencyGraph.noLinksPage', N'ru', N'Пока ни один документ не читает данные другого документа, связывать нечего: все шаблоны — в группе «Без связей».'),
    (N'dependencyGraph.noLinksPage', N'kz', N'Әзірге ешбір құжат басқа құжаттың деректерін оқымайды, байланыстыратын ештеңе жоқ: барлық үлгілер «Байланыссыз» тобында.'),
    (N'pipeline.description', N'ru', N'Как данные сущности источника попадают в документы: подключение, расписание, сбор, сопоставление, запись в документ.'),
    (N'pipeline.description', N'kz', N'Дереккөз мәнінің деректері құжаттарға қалай жетеді: қосылым, кесте, жинау, сәйкестендіру, құжатқа жазу.'),
    (N'myGroups.rolesCount', N'ru', N'Ролей: {count} (полный список ниже)'),
    (N'myGroups.rolesCount', N'kz', N'Рөлдер: {count} (толық тізім төменде)'),
    (N'gasComposition.deletedNamed', N'ru', N'Удалено: {name}.'),
    (N'gasComposition.deletedNamed', N'kz', N'Жойылды: {name}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- ADMPOL:admin-polish ── кінець секції ──

-- ADMPOL:admin-polish ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'version.publishNoSheets', N'en', N'Add at least one sheet first: there is nothing to publish in a version without sheets.', 1),
    (N'templates.versionCreatedEmpty', N'en', N'The version has been created.', 1),
    (N'sheets.editTitle', N'en', N'Edit sheet', 1),
    (N'tableDef.editTitle', N'en', N'Edit table', 1),
    (N'columns.editTitle', N'en', N'Edit column', 1),
    (N'headerFields.editTitle', N'en', N'Edit header field', 1),
    (N'rows.editTitle', N'en', N'Edit row', 1),
    (N'methodologies.moreActions', N'en', N'More', 1),
    (N'methodologies.mode.badge.Legacy', N'en', N'As in the old system', 1),
    (N'methodologies.mode.badge.Strict', N'en', N'Strict arithmetic', 1),
    (N'methodologies.kind.DataDriven', N'en', N'Calculates from data', 1),
    (N'methodologies.kind.Bespoke', N'en', N'Custom module', 1),
    (N'methodologies.kind.Library', N'en', N'Library of formulas', 1),
    (N'dependencyGraph.noLinksPage', N'en', N'No document reads data from another document yet, so there is nothing to connect: every template is in the “Without links” group.', 1),
    (N'pipeline.description', N'en', N'How the data of a source entity reaches documents: connection, schedule, collection, mapping, write to the document.', 1),
    (N'myGroups.rolesCount', N'en', N'Roles: {count} (full list below)', 1),
    (N'gasComposition.deletedNamed', N'en', N'Deleted: {name}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- ADMPOL:admin-polish ── кінець секції ──

-- ADMPOL:admin-polish ── змінені тексти наявних ключів (нове значення стоїть і в джерелі MERGE; епілог оновлює, лише поки в базі старе) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'ctor.formulasEmpty', N'en',
     N'This table has no formulas yet. Add one with the Formula button on a column or row.',
     N'This table has no formulas yet. The Formula button is on a row and on a calculated column (type Formula); an ordinary column has none.'),
    (N'ctor.formulasEmpty', N'ru',
     N'В этой таблице пока нет формул. Добавьте формулу кнопкой «Формула» у колонки или строки.',
     N'В этой таблице пока нет формул. Кнопка «Формула» есть у строки и у вычисляемой колонки (тип «Формула»); у обычной колонки её нет.'),
    (N'ctor.formulasEmpty', N'kz',
     N'Бұл кестеде әзірге формула жоқ. Баған немесе жол жанындағы «Формула» батырмасымен қосыңыз.',
     N'Бұл кестеде әзірге формула жоқ. «Формула» батырмасы жолда және есептелетін бағанда («Формула» түрі) бар; қарапайым бағанда жоқ.'),
    (N'audit.archiveWindow', N'en',
     N'Archive (older than 24 months)',
     N'Show archive (older than 24 months)'),
    (N'audit.archiveWindow', N'ru',
     N'Архив (старше 24 месяцев)',
     N'Показать архив (старше 24 месяцев)'),
    (N'audit.archiveWindow', N'kz',
     N'Мұрағат (24 айдан ескі)',
     N'Мұрағатты көрсету (24 айдан ескі)'),
    (N'security.dangerous', N'en',
     N'{count} dangerous permission(s)',
     N'Dangerous permissions: {count}'),
    (N'sources.endpointHint.PiSqlClient', N'en',
     N'ODBC connection string of the PI SQL Client driver: Driver={PI SQL Client};AF Server=<server>;AF Database=<database>;Integrated Security=SSPI. Do not put a user name or password here: choose User name and password under Authentication instead and remove Integrated Security. Up to 400 characters.',
     N'ODBC string: Driver={PI SQL Client};AF Server=<server>;AF Database=<database>;Integrated Security=SSPI. Set a login under Authentication, not here.'),
    (N'sources.endpointHint.PiSqlClient', N'ru',
     N'Строка подключения ODBC драйвера PI SQL Client: Driver={PI SQL Client};AF Server=<сервер>;AF Database=<база>;Integrated Security=SSPI. Имя пользователя и пароль сюда не вводите: выберите «Имя пользователя и пароль» в поле «Аутентификация» и уберите Integrated Security. До 400 символов.',
     N'Строка ODBC: Driver={PI SQL Client};AF Server=<сервер>;AF Database=<база>;Integrated Security=SSPI. Логин задаётся в поле «Аутентификация», не здесь.'),
    (N'sources.endpointHint.PiSqlClient', N'kz',
     N'PI SQL Client драйверінің ODBC қосылым жолы: Driver={PI SQL Client};AF Server=<сервер>;AF Database=<база>;Integrated Security=SSPI. Пайдаланушы аты мен құпиясөзді мұнда енгізбеңіз: «Аутентификация» өрісінде «Пайдаланушы аты және құпиясөз» тармағын таңдап, Integrated Security параметрін алып тастаңыз. 400 таңбаға дейін.',
     N'ODBC жолы: Driver={PI SQL Client};AF Server=<сервер>;AF Database=<база>;Integrated Security=SSPI. Логинді мұнда емес, «Аутентификация» өрісінде беріңіз.'),
    (N'sources.endpointHint.Sql', N'en',
     N'SQL Server connection string: Server=<server>;Database=<database>;Integrated Security=true. Do not put a user name or password here: choose User name and password under Authentication instead and remove Integrated Security. Up to 400 characters.',
     N'Connection string: Server=<server>;Database=<database>;Integrated Security=true. Set a login under Authentication, not here.'),
    (N'sources.endpointHint.Sql', N'ru',
     N'Строка подключения SQL Server: Server=<сервер>;Database=<база>;Integrated Security=true. Имя пользователя и пароль сюда не вводите: выберите «Имя пользователя и пароль» в поле «Аутентификация» и уберите Integrated Security. До 400 символов.',
     N'Строка подключения: Server=<сервер>;Database=<база>;Integrated Security=true. Логин задаётся в поле «Аутентификация», не здесь.'),
    (N'sources.endpointHint.Sql', N'kz',
     N'SQL Server қосылым жолы: Server=<сервер>;Database=<база>;Integrated Security=true. Пайдаланушы аты мен құпиясөзді мұнда енгізбеңіз: «Аутентификация» өрісінде «Пайдаланушы аты және құпиясөз» тармағын таңдап, Integrated Security параметрін алып тастаңыз. 400 таңбаға дейін.',
     N'Қосылым жолы: Server=<сервер>;Database=<база>;Integrated Security=true. Логинді мұнда емес, «Аутентификация» өрісінде беріңіз.'),
    (N'sources.endpointHint.PiWebApi', N'en',
     N'Base URL of PI Web API (http or https) without a user name or password; localhost and link-local addresses are rejected. Up to 400 characters.',
     N'Base URL of PI Web API (http or https), without a user name or password.'),
    (N'sources.endpointHint.PiWebApi', N'ru',
     N'Базовый URL PI Web API (http или https) без имени пользователя и пароля; localhost и link-local адреса отклоняются. До 400 символов.',
     N'Базовый URL PI Web API (http или https), без имени пользователя и пароля.'),
    (N'sources.endpointHint.PiWebApi', N'kz',
     N'PI Web API базалық URL мекенжайы (http немесе https), пайдаланушы атынсыз және құпиясөзсіз; localhost және link-local мекенжайлары қабылданбайды. 400 таңбаға дейін.',
     N'PI Web API базалық URL (http немесе https), пайдаланушы атынсыз және құпиясөзсіз.'),
    (N'sources.secondaryEndpointHint.PiSqlClient', N'en',
     N'An optional backup address in the same format as Endpoint. It is used for the rest of a collection run when the main address cannot be reached; it is not used when the login is refused.',
     N'Optional backup address, same format as Endpoint; used when the main address cannot be reached.'),
    (N'sources.secondaryEndpointHint.PiSqlClient', N'ru',
     N'Необязательный резервный адрес в том же формате, что и «Адрес». Используется до конца запуска сбора, если основной адрес недоступен; при отказе во входе не используется.',
     N'Необязательный резервный адрес в том же формате; используется, если основной недоступен.'),
    (N'sources.secondaryEndpointHint.PiSqlClient', N'kz',
     N'Міндетті емес резервтік мекенжай, «Мекенжай» өрісімен бірдей пішімде. Негізгі мекенжай қолжетімсіз болса, жинау іске қосылымының соңына дейін қолданылады; кіруден бас тартылғанда қолданылмайды.',
     N'Міндетті емес резервтік мекенжай, сол пішімде; негізгі қолжетімсіз болса қолданылады.'),
    (N'sources.secondaryEndpointHint.PiWebApi', N'en',
     N'An optional backup address in the same format as Endpoint. It is used for the rest of a collection run when the main address cannot be reached; it is not used when the login is refused.',
     N'Optional backup address, same format as Endpoint; used when the main address cannot be reached.'),
    (N'sources.secondaryEndpointHint.PiWebApi', N'ru',
     N'Необязательный резервный адрес в том же формате, что и «Адрес». Используется до конца запуска сбора, если основной адрес недоступен; при отказе во входе не используется.',
     N'Необязательный резервный адрес в том же формате; используется, если основной недоступен.'),
    (N'sources.secondaryEndpointHint.PiWebApi', N'kz',
     N'Міндетті емес резервтік мекенжай, «Мекенжай» өрісімен бірдей пішімде. Негізгі мекенжай қолжетімсіз болса, жинау іске қосылымының соңына дейін қолданылады; кіруден бас тартылғанда қолданылмайды.',
     N'Міндетті емес резервтік мекенжай, сол пішімде; негізгі қолжетімсіз болса қолданылады.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- ADMPOL:admin-polish ── кінець секції ──
