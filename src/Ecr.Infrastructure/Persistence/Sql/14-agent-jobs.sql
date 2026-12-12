-- ⚠ SET-опції задаються ЯВНО і першими: `sqlcmd` за замовчуванням має
-- `QUOTED_IDENTIFIER OFF`, а `SqlClient` — `ON`.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- src/Ecr.Infrastructure/Persistence/Sql/14-agent-jobs.sql
--
-- Регламент обслуговування завданнями SQL Server Agent (`D-66`).
--
-- ⛔ ЧОМУ НЕ ЗАСТОСУНОК. У застосунку немає ані DDL-прав, ані права запису в
-- `arc.*` — і це не обмеження, а рішення: процес, який приймає HTTP-запити,
-- не повинен уміти рухати партиції й видаляти роки. Тому обслуговування
-- виконує Agent під **окремим principal**, і застосунок про нього не знає.
--
-- ⚠ Цього скрипта не існувало, поки локально стояв SQL Server Express: у
-- ньому Agent відсутній ЯК КОМПОНЕНТ, тому регламент не було де перевірити
-- (`P-04`). Після переходу на Developer Edition перевірити можна, і скрипт
-- з'явився.
--
-- ⛔ Скрипт НЕ створює логін і не роздає прав: хто саме виконує обслуговування
-- — рішення DBA замовника, і вигадувати ім'я принципала за нього не можна.
--
-- ⛔ OPS-5 (аудит 2026-12): власник завдань — ЯВНИЙ логін не-sysadmin, змінна sqlcmd
-- `EcrAgentJobOwner` (`deploy-ecr.ps1 -AgentJobOwner`). Раніше власником ставав той, хто
-- виконав скрипт, — на першому розгортанні це sysadmin. Крок завдання власника-sysadmin Agent
-- виконує З ПРАВАМИ sysadmin, а крок викликає `arc.usp_EnsurePartitions`, яку може змінити
-- будь-хто з `ALTER` на схемі `arc` (db_owner, db_ddladmin бази ECR): правка процедури = код
-- із правами sysadmin щомісяця, тобто підвищення прав від адміністратора БАЗИ до адміністратора
-- ІНСТАНСУ. Власник-sysadmin відхиляється, якщо не задано `EcrAllowSysadminJobOwner = 1`
-- (свідомий виняток DBA). Мінімальні права власника — `docs/build/11-install-guide.md` §2.3 «Власник завдань SQL Agent».
-- ⚠ Без змінної `EcrAgentJobOwner` (змінна оточення процесу sqlcmd — так передає `deploy-ecr.ps1`, —
-- або `-v` для імені без пробілів) sqlcmd зупиняється ще до першого пакета («scripting variable
-- not defined») — це і є відмова за замовчуванням.
--
-- ⚠ Ідемпотентний: повторний запуск оновлює кроки й розклади, а не створює
-- другий комплект.

-- ⛔ Express визначається РЕДАКЦІЄЮ (`EngineEdition = 4`), а не відсутністю
-- msdb: msdb є на КОЖНОМУ інстансі, Express включно, тож колишня перевірка
-- `DB_ID('msdb') IS NULL` не спрацьовувала ніколи — на Express скрипт
-- створював завдання, які ніхто не виконає (служби Agent там немає як
-- компонента). Тепер Express — не помилка, а пропуск із поясненням: dev-стенд
-- на Express розгортається тим самим набором скриптів (`deploy-ecr.ps1
-- -AllowExpress`), а обслуговування там запускають руками.
--
-- ⚠ `SET NOEXEC ON` пропускає ВСІ наступні пакети до `SET NOEXEC OFF` у кінці
-- файлу: `GO` ділить скрипт на пакети, і `RETURN` вийшов би лише з першого.
-- NOEXEC діє під час виконання, не розбору, тому працює всередині `IF`.
IF CAST(SERVERPROPERTY('EngineEdition') AS int) = 4
BEGIN
    PRINT N'SQL Server Express: SQL Server Agent немає — завдання обслуговування НЕ створено. '
        + N'Обслуговування на Express виконувати вручну: EXEC arc.usp_EnsurePartitions '
        + N'(docs/admin/operations-runbook.md).';
    SET NOEXEC ON;
END
GO

-- ── 0. Власник завдань (OPS-5) ───────────────────────────────────────────
--
-- ⛔ Перевірка ДО будь-якої зміни в msdb: невідомий логін або sysadmin без явного дозволу —
-- помилка (severity 16: `sqlcmd -b` завершується з кодом 1) і `SET NOEXEC ON`, щоб і запуск БЕЗ
-- `-b` не дійшов до створення завдань. `IS_SRVROLEMEMBER` дає NULL, коли членство не визначити
-- (логін Windows-групи тощо): «не відомо, що не sysadmin» відхиляється так само, як sysadmin.
DECLARE @owner sysname = N'$(EcrAgentJobOwner)';
DECLARE @allowSysadmin bit = CASE WHEN N'$(EcrAllowSysadminJobOwner)' = N'1' THEN 1 ELSE 0 END;
DECLARE @ownerProblem nvarchar(400) =
    CASE
        WHEN LTRIM(RTRIM(@owner)) = N'' THEN
            N'EcrAgentJobOwner порожній: задайте логін-власника завдань SQL Agent, який не є sysadmin (deploy-ecr.ps1 -AgentJobOwner).'
        WHEN SUSER_ID(@owner) IS NULL THEN
            N'Логін ' + QUOTENAME(@owner) + N' (EcrAgentJobOwner) не існує на цьому інстансі.'
        WHEN ISNULL(IS_SRVROLEMEMBER(N'sysadmin', @owner), 1) <> 0 AND @allowSysadmin = 0 THEN
            N'Логін ' + QUOTENAME(@owner) + N' (EcrAgentJobOwner) є sysadmin або це не вдалося перевірити: крок завдання '
            + N'виконувався б із правами sysadmin. Потрібен окремий логін без sysadmin; свідомий виняток — EcrAllowSysadminJobOwner=1.'
    END;
IF @ownerProblem IS NOT NULL
BEGIN
    RAISERROR(N'%s', 16, 1, @ownerProblem);
    SET NOEXEC ON;
END
ELSE IF @allowSysadmin = 1 AND ISNULL(IS_SRVROLEMEMBER(N'sysadmin', @owner), 1) <> 0
    PRINT N'⚠ Власник завдань ' + QUOTENAME(@owner) + N' — sysadmin (EcrAllowSysadminJobOwner=1): кроки виконуються з правами sysadmin.';
GO

-- ── 1. Партиції на випередження ──────────────────────────────────────────
--
-- ⚠ Щомісяця, а не щодня: SPLIT порожньої партиції — операція метаданих, але
-- вона бере блокування схеми, і робити її щодня без потреби означає щодня
-- ризикувати вікном.
--
-- ⛔ Запас — шість місяців. Партиція, якої немає, не «створюється на льоту»:
-- запис за майбутній період потрапив би в останню наявну, а `$PARTITION`
-- повернув би для нього ту саму партицію, що й для попереднього року. Саме
-- через цю властивість архівація перевіряє межі окремо (`D-117`).
--
-- ⚠ Ім'я бази береться в КОЖНОМУ пакеті: змінна не переживає `GO`.
--
-- ⛔ Завдання спершу ВИДАЛЯЄТЬСЯ, потім створюється. `sp_add_jobstep` на
-- наявному кроці падає («step_name already exists»), а `sp_add_schedule`
-- мовчки створює ДРУГИЙ розклад із тим самим ім'ям — імена розкладів не
-- унікальні. Обидва роблять повторний запуск або помилкою, або тихим
-- дублюванням; видалити й створити наново — єдиний спосіб бути ідемпотентним.
--
-- ⚠ Розклад job-local (`sp_add_jobschedule`), а не спільний: спільний пережив
-- би видалення завдання і залишився б висіти нічий.
--
-- ⛔ S2-06 (аудит 2026-10-09b): ім'я завдання в `msdb` унікальне на ВЕСЬ інстанс, а не в базі, тож
-- ім'я без бази означало «одне завдання на інстанс»: `-FirstDeployment` для другої бази ECR на тому
-- самому інстансі (PROD і UAT) видаляв за іменем завдання першої й створював своє. Тому ім'я
-- несе базу — `ECR: Partitions ahead [<база>]` (ліміт sysname — 128 символів). Завдання під СТАРИМ
-- іменем (без бази) видаляється лише коли його крок виконується в ЦІЙ базі (`database_name`):
-- чуже старе завдання лишається — його перейменує розгортання тієї бази.
DECLARE @db sysname = DB_NAME();
DECLARE @job sysname = LEFT(N'ECR: Partitions ahead [' + @db + N']', 128);
-- ⛔ OPS-5: власник — перевірений у блоці 0 логін, а не той, хто виконує скрипт.
DECLARE @owner sysname = N'$(EcrAgentJobOwner)';

IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs AS j
             JOIN msdb.dbo.sysjobsteps AS s ON s.job_id = j.job_id
            WHERE j.name = N'ECR: Partitions ahead' AND s.database_name = @db)
    EXEC msdb.dbo.sp_delete_job @job_name = N'ECR: Partitions ahead', @delete_unused_schedule = 1;

IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs WHERE name = @job)
    EXEC msdb.dbo.sp_delete_job @job_name = @job, @delete_unused_schedule = 1;

EXEC msdb.dbo.sp_add_job
    @job_name = @job,
    @owner_login_name = @owner,
    @description = N'arc.usp_EnsurePartitions: межі партицій на 6 місяців уперед (D-66).',
    @enabled = 1;

EXEC msdb.dbo.sp_add_jobstep
    @job_name = @job,
    @step_name = N'EnsurePartitions',
    @subsystem = N'TSQL',
    @database_name = @db,
    @command = N'EXEC arc.usp_EnsurePartitions @MonthsAhead = 6;',
    @on_success_action = 1,
    @on_fail_action = 2,
    @retry_attempts = 0;

EXEC msdb.dbo.sp_add_jobschedule
    @job_name = @job,
    @name = N'ECR: monthly 02:40',
    @freq_type = 16,                  -- щомісяця
    @freq_interval = 1,               -- першого числа
    @freq_recurrence_factor = 1,
    @active_start_time = 24000;       -- 02:40

EXEC msdb.dbo.sp_add_jobserver @job_name = @job;
GO

-- ── 2. Фізичні інваріанти схеми ──────────────────────────────────────────
--
-- ⚠ Це НЕ дублювання нічної задачі застосунку. Та перевіряє предметні
-- інваріанти (осиротілі рядки, розбіжності підсумків); ця — фізичні: чи всі
-- індекси партиційованих таблиць лежать на своїй схемі і чи не лишився
-- недовірений зовнішній ключ. Перше знає застосунок, друге — лише база.
--
-- ⛔ Недовірений ключ тут не дрібниця: саме в такому стані опинялася база
-- після масового завантаження, і оптимізатор ігнорував ключ на найгарячішій
-- таблиці системи, не сказавши жодного слова.
--
-- ⛔ ВИМКНЕНІ ключі ловляться ТЕЖ, і це виправлення власної помилки. Перша
-- редакція фільтрувала `is_disabled = 0` — тобто пропускала саме ті ключі,
-- які не перевіряють нічого. Перевірено дією: `ALTER TABLE … NOCHECK
-- CONSTRAINT` знімає обмеження цілком, а завдання рапортувало успіх.
-- Вимкнений ключ гірший за недовірений: другий хоча б перевіряє вставки.
DECLARE @db sysname = DB_NAME();
-- ⛔ S2-06: ім'я з базою — див. пояснення в блоці 1.
DECLARE @job sysname = LEFT(N'ECR: Physical checks [' + @db + N']', 128);
DECLARE @owner sysname = N'$(EcrAgentJobOwner)';
DECLARE @physical nvarchar(max) = N'
IF EXISTS (SELECT 1 FROM sys.foreign_keys fk
            JOIN sys.tables t ON t.object_id = fk.parent_object_id
           WHERE (fk.is_not_trusted = 1 OR fk.is_disabled = 1)
             AND SCHEMA_NAME(t.schema_id) IN (N''doc'', N''calc'', N''aud''))
    THROW 50041, N''Є недовірені або ВИМКНЕНІ зовнішні ключі.'', 1;

IF EXISTS (SELECT 1 FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
           WHERE i.type IN (1, 2)
             AND SCHEMA_NAME(t.schema_id) = N''doc''
             AND t.name IN (N''TableInstance'', N''TableRow'', N''CellValue'')
             AND ds.type_desc <> N''PARTITION_SCHEME'')
    THROW 50042, N''Індекс партиційованої таблиці лежить поза схемою партиціонування.'', 1;';

IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs AS j
             JOIN msdb.dbo.sysjobsteps AS s ON s.job_id = j.job_id
            WHERE j.name = N'ECR: Physical checks' AND s.database_name = @db)
    EXEC msdb.dbo.sp_delete_job @job_name = N'ECR: Physical checks', @delete_unused_schedule = 1;

IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs WHERE name = @job)
    EXEC msdb.dbo.sp_delete_job @job_name = @job, @delete_unused_schedule = 1;

EXEC msdb.dbo.sp_add_job
    @job_name = @job,
    @owner_login_name = @owner,
    @description = N'Фізичні інваріанти схеми: довіреність FK, розміщення індексів (D-66).',
    @enabled = 1;

EXEC msdb.dbo.sp_add_jobstep
    @job_name = @job,
    @step_name = N'PhysicalChecks',
    @subsystem = N'TSQL',
    @database_name = @db,
    @command = @physical,
    @on_success_action = 1,
    @on_fail_action = 2,
    @retry_attempts = 0;

EXEC msdb.dbo.sp_add_jobschedule
    @job_name = @job,
    @name = N'ECR: nightly 03:10',
    @freq_type = 4,                   -- щодня
    @freq_interval = 1,
    @active_start_time = 31000;       -- 03:10

EXEC msdb.dbo.sp_add_jobserver @job_name = @job;
GO

-- ⛔ Архівація року завданням НЕ ставиться — свідомо. Вона змінює фізичне
-- розміщення даних і незворотна в межах вікна; задача, що робить це «за
-- розкладом», рано чи пізно заархівує рік, який ще правлять. Її запускає
-- людина: `EXEC arc.usp_ArchiveYear @ProjectId, @FromPeriodKey, @ToPeriodKey`.
PRINT N'Завдання SQL Agent створені. Власник — $(EcrAgentJobOwner) (EcrAgentJobOwner); права власника — 11-install-guide.md §2.3 «Власник завдань SQL Agent».';
GO

-- Кінець пропуску для Express (див. початок файлу). Виконується завжди: сесія
-- sqlcmd не має лишитися в NOEXEC, якщо після цього файлу піде інший.
SET NOEXEC OFF;
GO
