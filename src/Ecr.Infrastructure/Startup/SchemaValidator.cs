using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Startup;

/// <summary>
/// Середовище несумісне зі збіркою: старт зупинено (ФВ-7.9, <c>ECR-SYS-5031</c>).
/// </summary>
/// <remarks>
/// ⚠ Нащадок <see cref="InvalidOperationException"/>, а не <c>EcrException</c>:
/// цей виняток ніколи не доходить до HTTP — його кидає крок старту ДО того,
/// як застосунок почав приймати запити, тож арму в
/// <c>ExceptionHandlingMiddleware</c> і <c>messageKey</c> він не потребує
/// (каталог рядків на цей момент ще навіть не засіяно). Код несе
/// <see cref="ErrorCode"/> і перший фрагмент <see cref="Exception.Message"/> —
/// саме його адміністратор побачить у журналі старту.
/// </remarks>
public sealed class SchemaIncompatibleException : InvalidOperationException
{
    /// <summary>Створює виняток без тексту.</summary>
    public SchemaIncompatibleException()
    {
    }

    /// <summary>Створює виняток із текстом причини.</summary>
    /// <param name="message">Що несумісне і що виконати.</param>
    public SchemaIncompatibleException(string message)
        : base(message)
    {
    }

    /// <summary>Створює виняток із текстом причини і першопричиною.</summary>
    /// <param name="message">Що несумісне і що виконати.</param>
    /// <param name="innerException">Першопричина.</param>
    public SchemaIncompatibleException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Код зупинки старту — завжди <c>ECR-SYS-5031</c>.</summary>
    public string ErrorCode { get; } = ErrorCodes.StartupSchemaIncompatible;
}

/// <summary>
/// Перевірки при старті (ФВ-7.9). Мета — **впасти зрозуміло**, а не працювати
/// на несумісному середовищі й з'ясувати це на першому записі.
/// </summary>
/// <remarks>
/// Класифікація: помилка (зупинка старту, <see cref="SchemaIncompatibleException"/>)
/// — непідтримувана редакція/версія, рівень сумісності бази нижче 130,
/// незастосовані міграції в Validate, база
/// новіша за збірку, немає файлових груп, функцій чи схем партиціонування.
/// Критично без зупинки (<see cref="Critical"/>) — вимкнений RCSI (D-102).
/// Попередження (<see cref="Warnings"/>) — чутливе до регістру зіставлення, запас
/// партицій менше двох: це виправляє DBA, не застосунок.
/// Викликається з <c>StartupSequence</c> — єдине джерело цих перевірок.
/// </remarks>
public sealed class SchemaValidator(
    EcrDbContext db, ISqlCapabilities capabilities, Domain.Abstractions.IClock clock)
{
    /// <summary>
    /// Найнижча підтримувана мажорна версія SQL Server.
    /// </summary>
    /// <remarks>
    /// ⛔ 13 — це 2016. До 2016 SP1 партиціонування, columnstore і компресія
    /// доступні лише в Enterprise, тобто на Standard **модель архівації не
    /// працює в принципі** (АРХ-7). Це не «повільніше», а «неможливо», тому
    /// старт зупиняється, а не деградує.
    /// </remarks>
    private const int MinimumMajorVersion = 13;

    /// <summary>
    /// Найнижчий рівень сумісності бази (130 = SQL Server 2016).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>OPENJSON</c> (пошук, збір, зведення кампаній, читання архіву,
    /// методологія — <c>Persistence/*Store.cs</c>) існує лише за
    /// <c>COMPATIBILITY_LEVEL ≥ 130</c> — навіть на сервері 2019: база,
    /// відновлена зі старого бекапу чи створена з <c>model</c> на 120, лишає
    /// рівень старим. Без цієї перевірки застосунок стартує, а падає на першому
    /// записі з «Invalid object name 'OPENJSON'». Перевірка тут, а не в
    /// <c>01-filegroups.sql</c>: рівень може змінити DBA ПІСЛЯ розгортання, а
    /// старт — єдине місце, яке бачить базу щоразу.
    /// </remarks>
    private const int MinimumCompatibilityLevel = 130;

    /// <summary>Файлові групи, без яких фізична модель не існує.</summary>
    private static readonly string[] RequiredFilegroups =
        ["DATA_HOT", "DATA_ARCHIVE", "AUDIT", "INDEXES"];

    /// <summary>Функції партиціонування, на яких стоять схеми нижче.</summary>
    private static readonly string[] RequiredPartitionFunctions =
        ["pf_ByPeriodKey", "pf_AuditByMonth"];

    /// <summary>Схеми партиціонування, без яких не працює архівація.</summary>
    private static readonly string[] RequiredPartitionSchemes =
        ["ps_ByPeriodKey", "ps_AuditByMonth"];

    /// <summary>Попередження, які не зупиняють старт, але мають бути видні.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>
    /// Критичні знахідки (ФВ-7.9, D-102): старт НЕ зупиняють, але пишуться в журнал
    /// рівнем Critical, а <c>/health/ready</c> у цьому стані — 503.
    /// </summary>
    /// <remarks>
    /// Зараз тут лише вимкнений RCSI. Не виняток: скрипт розгортання
    /// (<c>deploy-ecr</c>, <c>setup-dev-db</c>, фікстура тестів) виконує
    /// <c>06-rcsi.sql</c> ДО першого старту застосунку, а на чинній базі його вмикає
    /// DBA у вікні обслуговування — зупинений старт цього не виправив би.
    /// </remarks>
    public IReadOnlyList<string> Critical => _critical;

    private readonly List<string> _warnings = [];

    private readonly List<string> _critical = [];

    /// <summary>Виконує послідовність перевірок.</summary>
    /// <param name="startupMode"><c>Validate</c> у прод, <c>Migrate</c> у dev/test.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="InvalidOperationException">
    /// Середовище непридатне; повідомлення пояснює, що саме і як виправити.
    /// </exception>
    public async Task ValidateAsync(string startupMode, CancellationToken ct)
    {
        _warnings.Clear();
        _critical.Clear();

        await ValidateEditionAsync().ConfigureAwait(false);

        // ⚠ ДО міграцій: у режимі Migrate вони самі використовують OPENJSON і
        // на рівні 120 падали б посеред DDL із текстом, що не каже, як виправити.
        await ValidateCompatibilityLevelAsync(ct).ConfigureAwait(false);
        await ValidateMigrationsAsync(startupMode, ct).ConfigureAwait(false);
        var release = await SchemaReleaseMismatchAsync(db, CodeRelease, ct).ConfigureAwait(false);
        if (release is not null)
        {
            throw new SchemaIncompatibleException(release);
        }

        await ValidatePhysicalModelAsync(ct).ConfigureAwait(false);
        await ValidateRequiredProceduresAsync(ct).ConfigureAwait(false);
        await ValidateRuntimeOptionsAsync(ct).ConfigureAwait(false);
        await ValidateSqlOnlyProceduresAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Procedures of <c>Sql/*.sql</c> without which a page does not open; unlike <see cref="SqlOnlyProcedures"/> they stop the start.</summary>
    internal static readonly string[] RequiredProcedures = [DocumentIssueCounts.Procedure];

    /// <summary>
    /// Stops the start when a required procedure is missing or the account may not run it: the two look the same from here, so the message names
    /// both. Where not even a table can be seen, nothing is known and nothing is stopped.
    /// </summary>
    internal async Task ValidateRequiredProceduresAsync(CancellationToken ct)
    {
        var names = System.Text.Json.JsonSerializer.Serialize(RequiredProcedures);
        var missing = await db.Database
            .SqlQueryRaw<string>(
                "SELECT n.value AS Value FROM OPENJSON({0}) n WHERE OBJECT_ID({1}, N'U') IS NOT NULL " +
                "AND ISNULL(HAS_PERMS_BY_NAME(n.value, N'OBJECT', N'EXECUTE'), 0) = 0",
                names, MetadataCanary)
            .ToListAsync(ct).ConfigureAwait(false);
        if (missing.Count > 0)
        {
            throw Incompatible(
                $"The database has no procedure {string.Join(", ", missing)}, or the service account has no EXECUTE on it. Start stopped. " +
                "Either the schema step of the update was left out - run deploy-ecr.ps1 without -SkipSchema (runbook, p. 8) - " +
                "or the DBA has not run GRANT EXECUTE (runbook, rights of the service account).");
        }
    }

    /// <summary>
    /// Procedures that exist ONLY in <c>Sql/*.sql</c> (no EF migration creates them; <c>deploy-ecr.ps1</c> step 2 does).
    /// Add a new Sql-only procedure here, in one place.
    /// </summary>
    internal static readonly string[] SqlOnlyProcedures =
    [
        "rpt.usp_GenerateTemplateViews",
        "rpt.usp_GenerateStableViews",
    ];

    /// <summary>Known EF table used to tell "procedure missing" from "metadata not visible to this login".</summary>
    private const string MetadataCanary = "sys_ecr.UiString";

    /// <summary>
    /// Non-fatal: warns when Sql-only procedures are missing (database updated without the Sql step of
    /// <c>deploy-ecr.ps1</c>, e.g. <c>-SkipSchema</c>). Names go only to <see cref="Warnings"/> (server log, never
    /// <c>/health</c>). If the canary table is not visible either, the login cannot see metadata: no warning (cannot determine).
    /// Any SQL failure here is swallowed - this check must never stop startup.
    /// </summary>
    internal async Task ValidateSqlOnlyProceduresAsync(CancellationToken ct)
    {
        try
        {
            var missing = new List<string>();
            foreach (var name in SqlOnlyProcedures)
            {
                var state = await db.Database
                    .SqlQueryRaw<int>(
                        "SELECT CASE WHEN OBJECT_ID({1}, N'P') IS NOT NULL THEN 0 " +
                        "WHEN OBJECT_ID({0}, N'U') IS NULL THEN -1 ELSE 1 END AS Value",
                        MetadataCanary, name)
                    .ToListAsync(ct).ConfigureAwait(false);
                if (state.Count > 0 && state[0] == 1)
                {
                    missing.Add(name);
                }
            }

            if (missing.Count > 0)
            {
                // ⚠ DB-1: без права на об'єкт OBJECT_ID теж дає NULL, а таблицю-канарку служба бачить через db_datareader,
                // тож «немає процедури» і «немає EXECUTE на неї» звідси не розрізнити — текст називає обидві причини.
                _warnings.Add(
                    $"Відсутні процедури, що створюються лише скриптами Sql, або обліковий запис служби не має на них EXECUTE ({missing.Count}): {string.Join(", ", missing)}. " +
                    "Або базу оновлено без кроку схеми deploy-ecr.ps1 — виконайте його без -SkipSchema (runbook §8), " +
                    "або DBA не видав GRANT EXECUTE (runbook, «Права облікового запису служби»); " +
                    "доти вʼюхи rpt.* для SSRS не генеруються.");
            }
        }
        catch (Microsoft.Data.SqlClient.SqlException)
        {
            // cannot determine - no warning, startup unaffected
        }
    }

    /// <summary>Редакція і версія сервера.</summary>
    private Task ValidateEditionAsync()
    {
        if (capabilities.EffectiveMode == SqlEditionMode.Standard
            && capabilities.ProductMajorVersion is > 0 and < MinimumMajorVersion)
        {
            throw Incompatible(
                $"SQL Server {capabilities.ProductMajorVersion} ({capabilities.EditionName}) " +
                "у режимі Standard не підтримує партиціонування, columnstore і компресію — " +
                "модель архівації на ньому не працює. Потрібен SQL Server 2016 SP1 або новіший " +
                "(АРХ-7).");
        }

        return Task.CompletedTask;
    }

    /// <summary>Рівень сумісності бази: нижче 130 немає <c>OPENJSON</c>.</summary>
    private async Task ValidateCompatibilityLevelAsync(CancellationToken ct)
    {
        var levels = await db.Database
            .SqlQueryRaw<int>(
                "SELECT CAST(compatibility_level AS int) AS Value FROM sys.databases WHERE name = DB_NAME()")
            .ToListAsync(ct).ConfigureAwait(false);

        if (levels.Count > 0 && levels[0] < MinimumCompatibilityLevel)
        {
            throw Incompatible(
                $"Database compatibility level {levels[0]} is lower than {MinimumCompatibilityLevel}: " +
                "without it there is no OPENJSON, and search, collection and data reads will not work. Run (DBA): " +
                $"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {MinimumCompatibilityLevel}; " +
                "або вище, до рівня версії сервера.");
        }
    }

    /// <summary>
    /// Розбіжність міграцій бази й збірки в будь-який бік — текст причини (з кодом
    /// <c>ECR-SYS-5031</c>) або <c>null</c>, якщо збігаються.
    /// </summary>
    /// <param name="db">Контекст бази, яку звіряємо.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Текст причини або <c>null</c>.</returns>
    /// <remarks>
    /// ⛔ R6-X4/X4-02: дочірній воркер черги (<c>Ecr.Worker --child</c>) не має режиму
    /// <c>Migrate</c> і не бере задач на схемі іншої версії ні в який бік: старий воркер
    /// на новій схемі (вузол B, D-32) чи новий — на ще не накоченій. Той самий критерій і текст,
    /// що в <see cref="ValidateAsync"/> Api у режимі <c>Validate</c>.
    /// </remarks>
    public static async Task<string?> MigrationMismatchAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);

        var unknown = applied.Except(known).ToList();
        if (unknown.Count > 0)
        {
            return Incompatible(UnknownMigrationsText(unknown)).Message;
        }

        var pending = known.Except(applied).ToList();
        return pending.Count > 0 ? Incompatible(PendingMigrationsText(pending)).Message : null;
    }

    /// <summary>Ім'я розширеної властивості бази зі штампом релізу схеми (пише <c>deploy-ecr.ps1</c>, крок 2).</summary>
    public const string SchemaReleaseProperty = "ECR.SchemaRelease";

    /// <summary>Префікс штампа «крок 2 почато, не завершено» (R7-Y3/Y3-02).</summary>
    private const string SchemaReleaseIncompletePrefix = "incomplete:";

    /// <summary>Версія цієї збірки (<c>build-msi.ps1</c>: <c>-p:Version</c> = <c>ProductVersion</c> MSI).</summary>
    public static Version CodeRelease => typeof(SchemaValidator).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>
    /// Схему бази накочено НОВІШИМ релізом, ніж ця збірка, або її оновлення не завершено, — текст причини (з кодом
    /// <c>ECR-SYS-5031</c>) або <c>null</c>.
    /// </summary>
    /// <param name="db">Контекст бази.</param>
    /// <param name="code">Версія збірки (порівнюються три поля).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Текст причини або <c>null</c>.</returns>
    /// <remarks>
    /// ⛔ R6-X4/X4-03: міграції EF не бачать змін лише в <c>Sql/*.sql</c> (TVP, процедури, тригери,
    /// <c>aud.*</c>), тож старий код на новій SQL-схемі проходив звірку міграцій. Штамп
    /// <see cref="SchemaReleaseProperty"/> пише крок 2 <c>deploy-ecr.ps1</c> після останнього скрипта.
    /// Без штампа (база до R6-X4, dev/тест-база) чи з нерозбірним — не відмова: звіряти нема з чим.
    /// Старіший штамп — теж не відмова тут (новий код на ще не оновленій схемі ловить
    /// <c>-SkipSchema</c> скрипта і звірка міграцій).
    /// ⛔ R7-Y3/Y3-02: штамп <c>incomplete:&lt;версія&gt;</c> (крок 2 ставить його ДО першого скрипта) —
    /// крок 2 упав посередині, частину <c>Sql/*.sql</c> не накочено: відмова за будь-якої версії збірки.
    /// </remarks>
    public static async Task<string?> SchemaReleaseMismatchAsync(EcrDbContext db, Version code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(code);
        var stamps = await db.Database
            .SqlQueryRaw<string>(
                "SELECT CAST(value AS nvarchar(64)) AS Value FROM sys.extended_properties " +
                "WHERE class = 0 AND name = N'" + SchemaReleaseProperty + "' AND value IS NOT NULL")
            .ToListAsync(ct).ConfigureAwait(false);
        if (stamps.Count > 0 && stamps[0].StartsWith(SchemaReleaseIncompletePrefix, StringComparison.Ordinal))
        {
            return Incompatible(
                $"The update of the database schema to {stamps[0][SchemaReleaseIncompletePrefix.Length..]} was started and not finished " +
                "(step 2 of deploy-ecr.ps1 failed midway, a part of the scripts of the folder Sql has not run). The start is stopped - " +
                "run deploy-ecr.ps1 again with the schema, without -SkipSchema (runbook, section 8).").Message;
        }

        if (stamps.Count == 0 || !Version.TryParse(stamps[0], out var stamped))
        {
            return null;
        }

        var schema = new Version(stamped.Major, stamped.Minor, Math.Max(stamped.Build, 0));
        var build = new Version(code.Major, code.Minor, Math.Max(code.Build, 0));
        return schema > build
            ? Incompatible(
                $"The database schema comes from package {schema}, and this build is {build}: old code on a newer schema " +
                $"(scripts of the folder Sql outside the EF migrations). The start is stopped - update this node with package {schema} " +
                "(deploy-ecr.ps1 -SkipSchema, runbook, section 8).").Message
            : null;
    }

    private static string UnknownMigrationsText(List<string> unknown)
        => $"The database has migrations that this build does not have: {string.Join(", ", unknown)}. " +
           "It looks like an older version of the application on a newer database. The start is stopped.";

    // ⚠ Початок речення «The database schema is out of date» — той самий, що давав
    // старий крок `StartupSequence.ApplySchemaModeAsync`: на нього
    // спирається тест реального старту (`StartupSchemaCheckTests`).
    private static string PendingMigrationsText(List<string> pending)
        => $"The database schema is out of date: migrations not applied - {pending.Count} ({string.Join(", ", pending)}). " +
           "In the mode Validate the application does not start: to work on a schema that does not fit " +
           "is worse than not to work (D-66).";

    /// <summary>Стан міграцій.</summary>
    private async Task ValidateMigrationsAsync(string startupMode, CancellationToken ct)
    {
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);

        // ⚠ Міграція, яка є в БД і якої немає у збірці, означає відкат версії
        // застосунку на вже мігровану базу. Це фатально в будь-якому режимі:
        // старший код міг змінити схему так, як молодший не розуміє, і
        // «спробувати попрацювати» тут означає псувати дані.
        var unknown = applied.Except(known).ToList();
        if (unknown.Count > 0)
        {
            throw Incompatible(UnknownMigrationsText(unknown));
        }

        var pending = known.Except(applied).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        if (!string.Equals(startupMode, "Migrate", StringComparison.OrdinalIgnoreCase))
        {
            throw Incompatible(PendingMigrationsText(pending));
        }

        // ⚠ sp_getapplock: два інстанси, які стартують одночасно, інакше
        // мігрують паралельно. EF цього не координує, і результат — гонка на
        // DDL, яку неможливо відтворити в тестах.
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await AcquireMigrationLockAsync(connection, MigrationLockTimeoutMs, ct).ConfigureAwait(false);

        try
        {
            await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await using var release = connection.CreateCommand();
            release.CommandText =
                "EXEC sp_releaseapplock @Resource = N'Ecr.Migrate', @LockOwner = 'Session';";
            await release.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Скільки старт чекає на блокування міграції іншого вузла, мс.</summary>
    internal const int MigrationLockTimeoutMs = 120_000;

    /// <summary>
    /// Бере блокування міграції (<c>sp_getapplock</c>, сеансове); не взяте — відмова старту.
    /// </summary>
    /// <param name="connection">Відкрите підключення — воно ж тримає блокування до <c>sp_releaseapplock</c>.</param>
    /// <param name="lockTimeoutMs">Скільки чекати блокування, мс.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="SchemaIncompatibleException">Блокування не отримано за <paramref name="lockTimeoutMs"/>.</exception>
    /// <remarks>
    /// ⛔ Y2-05 (аудит R11). Дві хиби. (1) Код повернення <c>sp_getapplock</c> ігнорувався: не взяте за 120 с
    /// блокування (інший вузол ще мігрує) давало <c>-1</c>, і цей вузол усе одно запускав <c>MigrateAsync</c> —
    /// паралельні DDL, рівно та гонка, від якої блокування існує. (2) <c>CommandTimeout</c> команди — типові 30 с
    /// — менший за <c>@LockTimeout</c> 120 с: клієнт обривав очікування вчетверо раніше, ніж сервер
    /// відмовив би, і старт падав сирим <c>SqlException</c> «Execution Timeout Expired» замість зрозумілої причини.
    /// Тепер таймаут команди — із запасом над очікуванням блокування, а код повернення перевіряється
    /// (<c>&lt; 0</c> — не отримано: 0/1 — взято негайно/після очікування).
    /// </remarks>
    internal static async Task AcquireMigrationLockAsync(SqlConnection connection, int lockTimeoutMs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using var acquire = connection.CreateCommand();
        acquire.CommandText =
            "DECLARE @rc int; " +
            "EXEC @rc = sp_getapplock @Resource = N'Ecr.Migrate', @LockMode = 'Exclusive', " +
            "@LockOwner = 'Session', @LockTimeout = @timeout; SELECT @rc;";
        acquire.Parameters.AddWithValue("@timeout", lockTimeoutMs);
        acquire.CommandTimeout = (lockTimeoutMs / 1000) + 30;

        var code = Convert.ToInt32(await acquire.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        if (code < 0)
        {
            throw Incompatible(
                $"Could not acquire the schema migration lock (Ecr.Migrate) within {lockTimeoutMs / 1000} s " +
                $"(sp_getapplock returned {code}): another node is still migrating the database. Startup stopped - retry the launch " +
                "when the migration finishes.");
        }
    }

    /// <summary>Файлові групи і схеми партиціонування.</summary>
    private async Task ValidatePhysicalModelAsync(CancellationToken ct)
    {
        var filegroups = await db.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM sys.filegroups")
            .ToListAsync(ct).ConfigureAwait(false);

        var missingGroups = RequiredFilegroups
            .Where(fg => !filegroups.Contains(fg, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (missingGroups.Count > 0)
        {
            throw Incompatible(
                $"Missing filegroups: {string.Join(", ", missingGroups)}. " +
                "Run src/Ecr.Infrastructure/Persistence/Sql/01-filegroups.sql.");
        }

        var functions = await db.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM sys.partition_functions")
            .ToListAsync(ct).ConfigureAwait(false);

        var missingFunctions = RequiredPartitionFunctions
            .Where(pf => !functions.Contains(pf, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (missingFunctions.Count > 0)
        {
            throw Incompatible(
                $"Missing partition functions: {string.Join(", ", missingFunctions)}. " +
                "Run src/Ecr.Infrastructure/Persistence/Sql/02-partitions.sql.");
        }

        var schemes = await db.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM sys.partition_schemes")
            .ToListAsync(ct).ConfigureAwait(false);

        var missingSchemes = RequiredPartitionSchemes
            .Where(ps => !schemes.Contains(ps, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (missingSchemes.Count > 0)
        {
            throw Incompatible(
                $"Missing partition schemes: {string.Join(", ", missingSchemes)}. " +
                "Run src/Ecr.Infrastructure/Persistence/Sql/02-partitions.sql.");
        }
    }

    /// <summary>Зупинка старту: код попереду тексту, щоб його було видно в журналі.</summary>
    private static SchemaIncompatibleException Incompatible(string text)
        => new($"{ErrorCodes.StartupSchemaIncompatible}: {text}");

    /// <summary>RCSI — критичний стан без зупинки; зіставлення й запас партицій — попередження.</summary>
    /// <remarks>
    /// ⚠ Вмикання RCSI — операція DBA і потребує вікна (<c>ALTER DATABASE …
    /// WITH ROLLBACK IMMEDIATE</c> обриває чужі сеанси). Зупиняти старт через
    /// те, чого застосунок не має права виправити, означало б зробити його
    /// незапускним без DBA. Тому — <see cref="Critical"/> у журналі (D-102: «перевірка
    /// при старті лишається Critical») і Unhealthy у <c>/health/ready</c>
    /// (<c>DatabaseHealthCheck</c>, живий запит), а не виняток.
    /// </remarks>
    private async Task ValidateRuntimeOptionsAsync(CancellationToken ct)
    {
        if (!capabilities.IsReadCommittedSnapshotOn)
        {
            _critical.Add(
                "RCSI вимкнено: у пік останнього дня періоду читання блокуватимуть запис (D-29), " +
                "черга задач не захоплюватиме задачі, /health/ready відповідатиме 503. " +
                "Виконайте Sql/06-rcsi.sql у вікні обслуговування (розгортання deploy-ecr робить це до старту).");
        }

        // ⚠ Зіставлення бази перевіряється саме тут, а не в `01-filegroups.sql`:
        // скрипт бачить лише той інстанс, де його запустили, а помилка виявиться
        // на іншому (`Q-061`). Чутливе до регістру зіставлення тихо змінює
        // ПОВЕДІНКУ УНІКАЛЬНОСТІ бізнес-кодів: `UQ_Template_Code` перестає
        // вважати `ABC` і `abc` одним кодом, і той самий seed на двох інстансах
        // дає різний результат. Це попередження, а не зупинка, з тієї ж
        // причини, що й RCSI: змінити зіставлення бази застосунок не може.
        var collation = await db.Database
            .SqlQueryRaw<string>(
                "SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(200)) AS Value")
            .ToListAsync(ct).ConfigureAwait(false);

        if (collation.Count > 0 && collation[0] is { } name
            && name.Contains("_CS", StringComparison.OrdinalIgnoreCase))
        {
            _warnings.Add(
                $"Зіставлення бази {name} чутливе до регістру. " +
                "Унікальність бізнес-кодів (UQ_Template_Code, UQ_Unit_Code, UQ_Role) " +
                "працюватиме інакше, ніж на еталонному Latin1_General_100_CI_AS_SC (02a §1).");
        }

        var now = clock.UtcNow;
        var currentKey = (now.Year * 100) + now.Month;

        var ahead = await db.Database
            .SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value
                FROM sys.partition_range_values rv
                JOIN sys.partition_functions pf ON pf.function_id = rv.function_id
                WHERE pf.name = 'pf_ByPeriodKey' AND CAST(rv.value AS int) > {0}
                """,
                currentKey)
            .ToListAsync(ct).ConfigureAwait(false);

        if (ahead.Count > 0 && ahead[0] < 2)
        {
            _warnings.Add(
                $"Запас партицій {ahead[0]}: менше за два періоди попереду. " +
                "Виконайте 04-partition-maintenance.sql.");
        }
    }
}
