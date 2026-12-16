-- ⚠ SET-опції задаються ЯВНО і першими.
-- `sqlcmd` за замовчуванням має `QUOTED_IDENTIFIER OFF`, а `SqlClient` — `ON`.
-- Через це скрипт, який проходить у тестах (їх виконує SqlClient), падає в
-- розгортанні (його виконує DBA через sqlcmd, `09-commands.md` §3) на будь-якій
-- таблиці з фільтрованим індексом або індексованою в'юхою. Опція ще й
-- ЗАПАМ'ЯТОВУЄТЬСЯ в момент створення процедури — тому її треба поставити до
-- першого `CREATE`, а не «якось у сесії».
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- src/Ecr.Infrastructure/Persistence/Sql/08-system-tables.sql
--
-- Таблиці схеми `sys_ecr` — системні реєстри і каталог рядків інтерфейсу.
--
-- ⚠ ЧОМУ НЕ МІГРАЦІЯ EF
-- У жодної з цих таблиць **немає доменної сутності** — і це навмисно
-- (`05b-skeleton-domain.md` їх не оголошує). Доступ до каталогу йде через порт
-- `IUiStringCatalog` (`02-contracts.md` §5), а не через `DbSet`, бо це не
-- предметна модель, а довідник рядків, який читається зрізом на мову і
-- кешується за `ETag`. А що не в моделі EF — того міграція не створить.
-- Без цього скрипта seed падає на першому ж `MERGE sys_ecr.Language`.
--
-- Той самий поділ, що й у `07-partition-tables.sql`: EF володіє тим, що є в
-- моделі; скрипти — тим, чого в ній немає.
--
-- Скрипт ідемпотентний: усе під `IF NOT EXISTS`.
-- ПОРЯДОК ЗАПУСКУ: після міграцій EF, перед seed.

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF SCHEMA_ID(N'sys_ecr') IS NULL
    EXEC(N'CREATE SCHEMA sys_ecr AUTHORIZATION dbo;');
GO

IF OBJECT_ID(N'sys_ecr.Language', N'U') IS NULL
BEGIN
    CREATE TABLE sys_ecr.Language
    (
        Code        nvarchar(8)   NOT NULL,   -- 'en', 'ru', 'kz'
        NameNative  nvarchar(100) NOT NULL,
        Ordinal     int           NOT NULL,
        IsDefault   bit           NOT NULL CONSTRAINT DF_Language_Default DEFAULT(0),
        IsActive    bit           NOT NULL CONSTRAINT DF_Language_Active  DEFAULT(1),
        CONSTRAINT PK_Language PRIMARY KEY (Code)
    );

    -- Рівно одна мова за замовчуванням
    CREATE UNIQUE INDEX UX_Language_Default ON sys_ecr.Language (IsDefault) WHERE IsDefault = 1;
END
GO

IF OBJECT_ID(N'sys_ecr.SystemSetting', N'U') IS NULL
BEGIN
    CREATE TABLE sys_ecr.SystemSetting
    (
        [Key]       nvarchar(100)  NOT NULL,
        Value       nvarchar(max)  NULL,
        Description nvarchar(400)  NULL,
        ModifiedAt  datetime2(3)   NOT NULL,
        ModifiedByUserId int       NULL,
        CONSTRAINT PK_SystemSetting PRIMARY KEY ([Key])
    );
END
GO

-- Каталог рядків інтерфейсу (D-95, ФВ-14.9). Тут лежить chrome клієнта —
-- меню, кнопки, підписи полів, тексти помилок форм. Причина: ФВ-14.9 обіцяє
-- «додати мову = запис у реєстр, не збірка клієнта», а це виконувано лише
-- тоді, коли рядки самого UI теж приходять із сервера.
IF OBJECT_ID(N'sys_ecr.UiString', N'U') IS NULL
BEGIN
    CREATE TABLE sys_ecr.UiString
    (
        [Key]        nvarchar(200) NOT NULL,   -- 'grid.paste.confirm', 'nav.templates'
        LanguageCode nvarchar(8)   NOT NULL,
        Value        nvarchar(1000) NOT NULL,
        -- 0 = Public: віддається АНОНІМНО (сторінка входу, помилки автентифікації,
        --     загальний chrome). 1 = Private: лише після входу.
        -- Причина розділення (D-114): анонімний каталог із підписами
        -- адміністративних областей і назвами прав розкрив би поверхню
        -- функціоналу тому, хто ще не увійшов (суперечило б ФВ-14.2).
        Scope        tinyint       NOT NULL CONSTRAINT DF_UiString_Scope DEFAULT(1),
        ModifiedAt   datetime2(3)  NOT NULL,
        ModifiedByUserId int       NULL,
        CONSTRAINT PK_UiString PRIMARY KEY ([Key], LanguageCode),
        CONSTRAINT FK_UiString_Lang FOREIGN KEY (LanguageCode)
            REFERENCES sys_ecr.Language (Code),
        CONSTRAINT CK_UiString_Scope CHECK (Scope IN (0, 1))
    );

    CREATE INDEX IX_UiString_Lang_Scope ON sys_ecr.UiString (LanguageCode, Scope)
        INCLUDE ([Key], Value);
END
GO

-- Версія каталогу: змінюється будь-яким записом у UiString і слугує ETag.
-- Без неї клієнт або тягне каталог щоразу, або показує застарілі підписи.
IF OBJECT_ID(N'sys_ecr.UiStringRevision', N'U') IS NULL
BEGIN
    CREATE TABLE sys_ecr.UiStringRevision
    (
        Id         tinyint       NOT NULL CONSTRAINT CK_UiRev_Single CHECK (Id = 1),
        Revision   int           NOT NULL,
        ModifiedAt datetime2(3)  NOT NULL,
        CONSTRAINT PK_UiStringRevision PRIMARY KEY (Id)
    );
END
GO

-- ✎ project-window (етап 6, §9 п.1): отримувачі сповіщень переходу року. Поза моделлю EF (план: етап 6 без
-- міграції); читає й пише порт `IProjectRolloverRecipientStore` (ProjectRolloverRecipientStore) сирим SQL у транзакції
-- викликача. Прав окремо не треба: звичайна таблиця, її покривають `db_datareader`/`db_datawriter` служби.
--   ProjectId NULL — системні типові (діють на проєкти без власного переліку).
--   Рівно одне з UserId / RoleId. Канали: Email (пошта), MyTasks («Мої завдання»).
-- ⚠ FK лише на проєкт (видалення проєкту прибирає його перелік). На користувача й роль FK НЕМАЄ навмисно: FK без дії
-- зламав би видалення ролі, а каскад — ризик «кількох шляхів каскаду»; рядок зниклої ролі/користувача читання
-- пропускає, а наступне збереження переліку прибирає.
-- Унікальність (ProjectId, UserId, RoleId): NULL в унікальному індексі SQL Server рівні між собою, тож дубль
-- системного рядка теж відхиляється.
IF OBJECT_ID(N'sys_ecr.ProjectRolloverRecipient', N'U') IS NULL
BEGIN
    CREATE TABLE sys_ecr.ProjectRolloverRecipient
    (
        Id         int  IDENTITY(1, 1) NOT NULL,
        ProjectId  int  NULL,
        UserId     int  NULL,
        RoleId     int  NULL,
        Email      bit  NOT NULL CONSTRAINT DF_ProjectRolloverRecipient_Email   DEFAULT (1),
        MyTasks    bit  NOT NULL CONSTRAINT DF_ProjectRolloverRecipient_MyTasks DEFAULT (1),
        CONSTRAINT PK_ProjectRolloverRecipient PRIMARY KEY (Id),
        CONSTRAINT FK_ProjectRolloverRecipient_Project FOREIGN KEY (ProjectId)
            REFERENCES doc.Project (Id) ON DELETE CASCADE,
        CONSTRAINT CK_ProjectRolloverRecipient_Target CHECK
            ((UserId IS NOT NULL AND RoleId IS NULL) OR (UserId IS NULL AND RoleId IS NOT NULL))
    );

    CREATE UNIQUE INDEX UQ_ProjectRolloverRecipient
        ON sys_ecr.ProjectRolloverRecipient (ProjectId, UserId, RoleId);
END
GO

-- ✎ project-window (етап 7, порція 2, P2): останній лист про архів на проєкт і вид — приборкання повторів листа «рік не
-- готовий» (новий лист — лише коли змінився відбиток причин або минуло 7 днів). Поза моделлю EF (без міграції); читає й
-- пише порт `IArchiveNoticeStore` (ArchiveNoticeStore) сирим SQL у транзакції позначки архіву, разом із рядком черги
-- листа. Прав окремо не треба: звичайна таблиця, її покривають `db_datareader`/`db_datawriter` служби.
--   Kind: 1 — «рік не готовий» (наступні види додають P7/P8). BlockersHash — SHA-256 переліку причин.
-- ⚠ FK на проєкт із каскадом: видалення проєкту прибирає його рядки. `arc.*` таблиця не стосується.
IF OBJECT_ID(N'sys_ecr.ArchiveNotice', N'U') IS NULL
BEGIN
    CREATE TABLE sys_ecr.ArchiveNotice
    (
        ProjectId    int           NOT NULL,
        Kind         tinyint       NOT NULL,
        BlockersHash binary(32)    NOT NULL,
        SentAt       datetime2(3)  NOT NULL,
        CONSTRAINT PK_ArchiveNotice PRIMARY KEY (ProjectId, Kind),
        CONSTRAINT FK_ArchiveNotice_Project FOREIGN KEY (ProjectId)
            REFERENCES doc.Project (Id) ON DELETE CASCADE
    );
END
GO

-- ✎ project-window (етап 7, порція 2, P8a, §10.5): черга повернень року з архіву. Рядок пише обробник «Повернути в роботу»
-- (`UnarchiveProjectHandler`), коли рік проєкту вже перенесено в `arc.*`; нічний диригент (`ArchiveTransferJob`) під паузою
-- фонових задач виконує `arc.usp_RestoreYear`, тоді в одній транзакції — проєкт `Active`, вікно, журнал, лист і `Status`.
-- Поза моделлю EF (без міграції); читає й пише порт `IArchiveRestoreQueue` (ArchiveRestoreQueue) сирим SQL. Прав окремо
-- не треба: звичайна таблиця (`db_datareader`/`db_datawriter`). `arc.*` таблиця не стосується.
--   Direction: `Restore` (інших напрямів черга поки не має). Status: Pending | Done | Failed | Refused | Cancelled
--   (✎ archive-tails: скасовано людиною до ночі, `DELETE /projects/{id}/unarchive`; диригент не бере).
--   Error — лише номер помилки бази («SQL 50011») чи тип винятку, без тексту (V-03 / L2-13); ✎ restore-retry — ОСТАННЯ
--   помилка (лишається й після повтору, що вдався чи скасованого).
--   ✎ restore-retry: Attempts — невдалих (технічний збій) нічних спроб; після збою запит знову `Pending`, доки
--   Attempts < 3 (`ArchiveRestoreRetry.MaxAttempts`), третій збій — `Failed` остаточно. `Refused`/`Cancelled` не повторюються.
-- ⚠ Один `Pending` на проєкт (фільтрований унікальний індекс): повторне натискання не ставить другого повернення.
-- ⚠ FK на проєкт із каскадом: видалення проєкту прибирає його запити.
IF OBJECT_ID(N'itg.ArchiveTransferRequest', N'U') IS NULL
BEGIN
    CREATE TABLE itg.ArchiveTransferRequest
    (
        Id               bigint         IDENTITY(1, 1) NOT NULL,
        Year             int            NOT NULL,
        Direction        nvarchar(16)   NOT NULL,
        ProjectId        int            NOT NULL,
        RequestedBy      int            NOT NULL,
        Reason           nvarchar(400)  NOT NULL,
        WindowOffsetDays int            NULL,
        Status           nvarchar(16)   NOT NULL CONSTRAINT DF_ArchiveTransferRequest_Status DEFAULT (N'Pending'),
        CreatedAt        datetime2(3)   NOT NULL,
        DoneAt           datetime2(3)   NULL,
        Error            nvarchar(400)  NULL,
        Attempts         int            NOT NULL CONSTRAINT DF_ArchiveTransferRequest_Attempts DEFAULT (0),
        CONSTRAINT PK_ArchiveTransferRequest PRIMARY KEY (Id),
        CONSTRAINT FK_ArchiveTransferRequest_Project FOREIGN KEY (ProjectId)
            REFERENCES doc.Project (Id) ON DELETE CASCADE,
        CONSTRAINT CK_ArchiveTransferRequest_Direction CHECK (Direction IN (N'Restore')),
        CONSTRAINT CK_ArchiveTransferRequest_Status CHECK (Status IN (N'Pending', N'Done', N'Failed', N'Refused', N'Cancelled'))
    );

    CREATE UNIQUE INDEX UQ_ArchiveTransferRequest_Pending
        ON itg.ArchiveTransferRequest (ProjectId) WHERE Status = N'Pending';
END
GO

-- ✎ archive-tails (2026-12-16): стан `Cancelled` для бази, створеної до нього (обмеження без цього значення).
-- Ідемпотентно: обмеження перестворюється, лише коли в ньому ще немає `Cancelled`; наявні рядки його проходять.
IF EXISTS (SELECT 1 FROM sys.check_constraints
            WHERE name = N'CK_ArchiveTransferRequest_Status'
              AND parent_object_id = OBJECT_ID(N'itg.ArchiveTransferRequest')
              AND definition NOT LIKE N'%Cancelled%')
BEGIN
    ALTER TABLE itg.ArchiveTransferRequest DROP CONSTRAINT CK_ArchiveTransferRequest_Status;
    ALTER TABLE itg.ArchiveTransferRequest WITH CHECK ADD CONSTRAINT CK_ArchiveTransferRequest_Status
        CHECK (Status IN (N'Pending', N'Done', N'Failed', N'Refused', N'Cancelled'));
END
GO

-- ✎ restore-retry (2026-12-16): лічильник невдалих нічних спроб для бази, створеної до нього. Ідемпотентно: стовпець
-- додається, лише коли його немає; наявні рядки отримують 0 (значення за замовчуванням, NOT NULL).
IF COL_LENGTH(N'itg.ArchiveTransferRequest', N'Attempts') IS NULL
BEGIN
    ALTER TABLE itg.ArchiveTransferRequest
        ADD Attempts int NOT NULL CONSTRAINT DF_ArchiveTransferRequest_Attempts DEFAULT (0);
END
GO
