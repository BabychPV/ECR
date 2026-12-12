-- COLL:src1-odbc-driver ── ru/kz: білий список драйвера ODBC адреси PiSqlClient (аудит джерел SRC-1); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.dataSourceEndpointDriverNotAllowed', N'ru', N'Для PI SQL Client строка подключения должна называть драйвер Driver={PI SQL Client} (ровно один, без DSN=). Другие драйверы ODBC и системные DSN допускаются, только если администратор сервера добавил их в PiSqlClient:AllowedDrivers или PiSqlClient:AllowedDsns.'),
    (N'err.ECR-REQ-0422.dataSourceEndpointDriverNotAllowed', N'kz', N'PI SQL Client үшін қосылу жолы Driver={PI SQL Client} драйверін атауы тиіс (тек біреу, DSN=-сыз). Басқа ODBC драйверлері мен жүйелік DSN-дерге сервер әкімшісі оларды PiSqlClient:AllowedDrivers немесе PiSqlClient:AllowedDsns тізіміне қосқан жағдайда ғана рұқсат етіледі.'),
    (N'err.ECR-INT-0503.endpointDriverNotAllowed', N'ru', N'Адрес источника «{dataSource}» называет драйвер ODBC или DSN, которых нет в разрешённом списке: соединение не выполняется. Укажите в поле Endpoint источника Driver={PI SQL Client} или попросите администратора сервера добавить драйвер или DSN в PiSqlClient:AllowedDrivers / PiSqlClient:AllowedDsns.'),
    (N'err.ECR-INT-0503.endpointDriverNotAllowed', N'kz', N'«{dataSource}» көзінің мекенжайы рұқсат етілген тізімде жоқ ODBC драйверін немесе DSN-ді атайды: қосылу орындалмайды. Көздің Endpoint өрісінде Driver={PI SQL Client} көрсетіңіз немесе сервер әкімшісінен драйверді не DSN-ді PiSqlClient:AllowedDrivers / PiSqlClient:AllowedDsns тізіміне қосуды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:src1-odbc-driver ── кінець секції ──
-- COLL:src1-odbc-driver ── en: білий список драйвера ODBC адреси PiSqlClient (SRC-1); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.dataSourceEndpointDriverNotAllowed', N'en', N'For PI SQL Client the connection string must name the driver Driver={PI SQL Client} (exactly one, without DSN=). Other ODBC drivers and system DSNs are allowed only if the server administrator has added them to PiSqlClient:AllowedDrivers or PiSqlClient:AllowedDsns.', 1),
    (N'err.ECR-INT-0503.endpointDriverNotAllowed', N'en', N'The address of source "{dataSource}" names an ODBC driver or DSN that is not on the allowed list, so no connection is made. Set Driver={PI SQL Client} in the Endpoint field of the source, or ask the server administrator to add the driver or DSN to PiSqlClient:AllowedDrivers / PiSqlClient:AllowedDsns.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:src1-odbc-driver ── кінець секції ──
