using System.Security;

namespace Ecr.Setup;

/// <summary>
/// Спосіб розгортання, обраний на кроці 1 — визначає, чи показувати крок
/// "Пароль адміністратора" і який підпис має прапорець "-SkipSchema" на кроці бази даних.
/// </summary>
internal enum WizardMode
{
    FirstDeployment,
    Update,
}

/// <summary>Обліковий запис, під яким запускається служба (крок 2).</summary>
internal enum ServiceAccountMode
{
    LocalSystem,
    Gmsa,
    DomainUser,
}

/// <summary>Транспорт служби (крок «Транспорт», D14-08) — відповідає параметру deploy-ecr.ps1.</summary>
internal enum WizardTransport
{
    /// <summary><c>-HttpsThumbprint</c>: Kestrel слухає HTTPS із сертифікатом замовника.</summary>
    Https,

    /// <summary><c>-BehindHttpsProxy</c>: TLS завершується на проксі перед застосунком.</summary>
    Proxy,

    /// <summary><c>-AllowHttp</c>: лише стенд, cookie сеансу не Secure.</summary>
    Http,
}

/// <summary>
/// Спільний стан майстра — кожен крок читає з нього відповіді попередніх
/// кроків (передусім крок "Огляд") і записує власні відповіді через
/// <c>IWizardStep.Apply</c>. Паролі зберігаються як <see cref="SecureString"/>
/// від моменту введення до виклику <c>DeployRunner</c> — у відкритому
/// вигляді вони існують лише всередині побудови рядка підключення.
/// </summary>
/// <remarks>
/// ⚠ <c>&lt;c&gt;</c>, а не <c>cref</c>, на типи WinForms/PowerShell-частини
/// майстра: цей файл також компілюється в <c>Ecr.Architecture.Tests</c>
/// (S11), де тих типів немає.
/// </remarks>
internal sealed class WizardState
{
    // Крок 1 — режим.
    public WizardMode Mode { get; set; } = WizardMode.FirstDeployment;

    /// <summary>
    /// Режим, обраний на кроці 1 за замовчуванням.
    /// </summary>
    /// <remarks>
    /// ⛔ R5-U1/U1-03: служба EcrApi вже зареєстрована на цьому сервері — типово «Update». Раніше перемикач
    /// завжди стояв на «First deployment», а цей режим на живій базі обходив обов'язкову перевірку копії
    /// (S2-04/AN-117); остаточний запобіжник — у <c>deploy-ecr.ps1</c> (база з міграціями → відмова).
    /// </remarks>
    /// <param name="apiServiceInstalled">Чи є ключ служби <c>EcrApi</c> у реєстрі.</param>
    /// <returns>Типовий режим кроку 1.</returns>
    public static WizardMode DefaultMode(bool apiServiceInstalled) =>
        apiServiceInstalled ? WizardMode.Update : WizardMode.FirstDeployment;

    // Крок 2 — обліковий запис і мережа.
    // L10-03, D-282: типово gMSA, як і перемикач на кроці 2.
    public ServiceAccountMode ServiceAccountMode { get; set; } = ServiceAccountMode.Gmsa;
    public string? ServiceAccountName { get; set; }
    public SecureString? ServicePassword { get; set; }
    public int Port { get; set; } = 5000;

    /// <summary>
    /// Порт, який зараз слухає встановлена служба <c>EcrApi</c>: перша адреса <c>ASPNETCORE_URLS</c> з її
    /// <c>Environment</c> (<c>https://+:443;http://+:80</c> → 443), або <c>null</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ R9-F5/F5-02: MSI порт не пам'ятає, а майстер завжди передає <c>-AppPort</c>. Раніше поле стояло на
    /// 5000 і в режимі «Update», тож оновлення служби на 443 переносило її на 5000, а крок 7, що опитує вже
    /// новий порт, казав «Done». Тепер типове значення поля — поточний порт служби.
    /// </remarks>
    /// <param name="environment">Записи <c>ім'я=значення</c> з реєстру служби (може бути <c>null</c>).</param>
    /// <returns>Порт 1..65535 або <c>null</c>.</returns>
    public static int? PortFromServiceEnvironment(IEnumerable<string>? environment)
    {
        const string Prefix = "ASPNETCORE_URLS=";
        var urls = environment?.FirstOrDefault(e => e is not null && e.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase));
        if (urls is null)
        {
            return null;
        }

        var first = urls[Prefix.Length..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        var scheme = first?.IndexOf("://", StringComparison.Ordinal) ?? -1;
        if (first is null || scheme <= 0)
        {
            return null;
        }

        var authority = first[(scheme + 3)..];
        var slash = authority.IndexOf('/', StringComparison.Ordinal);
        if (slash >= 0)
        {
            authority = authority[..slash];
        }

        var colon = authority.LastIndexOf(':');
        return colon >= 0
            && int.TryParse(authority[(colon + 1)..], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port)
            && port is >= 1 and <= 65535
                ? port
                : null;
    }
    public string? MsiPath { get; set; }

    // Крок 3 — база даних.
    public string SqlInstance { get; set; } = @"localhost\SQLEXPRESS";
    public string Database { get; set; } = "ECR";
    public bool SqlAuthIsWindows { get; set; } = true;
    public string? SqlLogin { get; set; }
    public SecureString? SqlLoginPassword { get; set; }
    public bool SkipSchema { get; set; }

    /// <summary>
    /// Підпис прапорця «схему не застосовувати» на кроці бази.
    /// </summary>
    /// <remarks>
    /// ⛔ R9-F5/F5-01: прапорець є в ОБОХ режимах. У першому розгортанні — для повтору спроби, що впала
    /// ПІСЛЯ кроку 2 скрипта (схему вже накочено, тож <c>-FirstDeployment</c> без <c>-SkipSchema</c> скрипт
    /// відмовляє). Раніше майстер дозволяв пропуск лише в «Update», а «Update» не передає
    /// <c>-BootstrapPassword</c> — повтор закінчувався «Done» і системою без жодного адміністратора.
    /// </remarks>
    /// <param name="mode">Режим кроку 1.</param>
    /// <returns>Текст прапорця.</returns>
    public static string SkipSchemaLabel(WizardMode mode) =>
        mode == WizardMode.Update
            ? "Schema already applied separately (skip)"
            : "Schema already applied by a previous attempt of this first deployment (skip)";

    // ⛔ L10-04, D-333 (HU-12 R3 = A): довіряти сертифікату SQL Server без перевірки — свідомий
    // вибір адміністратора, ТИПОВО ВИМКНЕНО. Вимкнено — TrustServerCertificate=False і sqlcmd без
    // -C: з Encrypt=Mandatory сервер має пред'явити сертифікат, якому довіряє ця машина.
    public bool TrustSqlServerCertificate { get; set; }

    // ⛔ AN-117 (S2-04): копія бази перед оновленням схеми. `Backup` — що показала перевірка
    // msdb.dbo.backupset на кроці бази (null — не перевірялась); `BackupRiskAccepted` — явна позначка
    // «копію зроблено поза SQL Server / я приймаю ризик». Лише вона дає deploy-ecr.ps1 -SkipBackupCheck.
    public BackupCheckResult? Backup { get; set; }

    public bool BackupRiskAccepted { get; set; }

    /// <summary>
    /// Чи передати <c>-SkipBackupCheck</c>: лише оновлення, що змінює схему, і лише за явною позначкою людини.
    /// </summary>
    public bool SkipBackupCheck => Mode == WizardMode.Update && !SkipSchema && BackupRiskAccepted;

    /// <summary>
    /// Явна позначка на кроці бази: «інші вузли ECR зупинено вручну / сеанси з інших хостів — не ECR».
    /// </summary>
    /// <remarks>
    /// ⛔ X4-05 (аудит R6): крок 2 скрипта відмовляє, якщо до бази під'єднано застосунок (SqlClient або
    /// Application Name ECR*) з ІНШОГО хоста, і в тексті відмови радить <c>-SkipOtherNodesCheck</c>, якого
    /// майстер передати не вмів — оператор ішов у командний рядок і звикав вмикати обхід. Позначка типово
    /// знята; лише вона дає скрипту <c>-SkipOtherNodesCheck</c>.
    /// </remarks>
    public bool OtherNodesStoppedAccepted { get; set; }

    /// <summary>
    /// Чи передати <c>-SkipOtherNodesCheck</c>: лише коли скрипт змінює схему (з <c>-SkipSchema</c> перевірка
    /// інших вузлів у кроці 2 не виконується) і лише за явною позначкою людини.
    /// </summary>
    public bool SkipOtherNodesCheck => !SkipSchema && OtherNodesStoppedAccepted;

    // Крок 4 — пароль адміністратора (лише для FirstDeployment).
    public SecureString? BootstrapPassword { get; set; }

    // Крок «Сертифікат Data Protection» (S11): відбиток із Cert:\LocalMachine\My.
    // Не секрет — хеш публічного сертифіката; тому звичайний рядок.
    private string? _dataProtectionThumbprint;

    public string? DataProtectionThumbprint
    {
        get => _dataProtectionThumbprint;
        set
        {
            var normalized = DataProtectionCertificateRules.Normalize(value);
            _dataProtectionThumbprint = normalized.Length == 0 ? null : normalized;
        }
    }

    /// <summary>
    /// Чи годиться збережений відбиток зараз (S11) — перед стартом
    /// розгортання, а не лише при виборі на кроці.
    /// </summary>
    public bool TryValidateDataProtection(ICertificateSource source, DateTime now, out string error)
        => DataProtectionCertificateRules.TryValidate(DataProtectionThumbprint, source, now, out error);

    // Крок «Транспорт» (D14-08): HTTPS із сертифікатом (типово — рекомендований), TLS на проксі
    // або HTTP лише для стенда. Явний вибір — deploy-ecr.ps1 без жодного з трьох зупиняється.
    public WizardTransport Transport { get; set; } = WizardTransport.Https;

    private string? _httpsThumbprint;

    /// <summary>Відбиток сертифіката HTTPS; не секрет — хеш публічного сертифіката.</summary>
    public string? HttpsThumbprint
    {
        get => _httpsThumbprint;
        set
        {
            var normalized = DataProtectionCertificateRules.Normalize(value);
            _httpsThumbprint = normalized.Length == 0 ? null : normalized;
        }
    }

    /// <summary>
    /// ⛔ PSS-28: <c>AllowedHosts</c> — імена хоста, на які застосунок відповідає (нормалізоване, через <c>;</c>,
    /// або <c>*</c>). <c>null</c> — крок «Транспорт» ще не показано: параметр у <c>deploy-ecr.ps1</c> не йде.
    /// </summary>
    public string? AllowedHosts { get; set; }

    /// <summary>
    /// ⛔ OPS-5 (аудит 2026-12): логін-власник завдань SQL Agent (<c>deploy-ecr.ps1 -AgentJobOwner</c>), не sysadmin.
    /// Лише для першого розгортання; обходу sysadmin (<c>-AllowSysadminAgentJobOwner</c>) майстер свідомо не має.
    /// </summary>
    public string? AgentJobOwner { get; set; }

    /// <summary>
    /// Чому логін власника завдань не годиться; <c>null</c> — годиться (або оновлення, де поля немає).
    /// </summary>
    /// <remarks>
    /// ⚠ Той самий шаблон, що <c>ValidatePattern</c> параметра в <c>deploy-ecr.ps1</c>: значення йде змінною sqlcmd у
    /// рядковий літерал T-SQL, тому лапки, дужки, <c>;</c> і переноси заборонені. Обов'язкове на першому розгортанні:
    /// без нього скрипт завдань не створює, і межі партицій перестали б рухатися без жодного сигналу. Чи логін існує і
    /// чи не sysadmin, перевіряє сам <c>14-agent-jobs.sql</c> — до змін у <c>msdb</c>.
    /// </remarks>
    public static string? AgentJobOwnerProblem(string? owner, WizardMode mode)
    {
        if (mode != WizardMode.FirstDeployment)
        {
            return null;
        }

        var value = owner?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            return "Enter the SQL Agent job owner: a SQL Server login WITHOUT the sysadmin role "
                + "(install guide 11-install-guide.md section 2.3).";
        }

        if (value.Length > 128 || value.IndexOfAny(['\'', '"', '[', ']', ';', '\r', '\n']) >= 0)
        {
            return "The SQL Agent job owner must be a login name of at most 128 characters without quotes, "
                + "brackets or ';'.";
        }

        return null;
    }

    /// <summary>
    /// Чи годиться вибраний транспорт зараз: для HTTPS — сертифікат у сховищі, із ключем, чинний;
    /// для проксі й HTTP перевіряти нічого.
    /// </summary>
    public bool TryValidateTransport(ICertificateSource source, DateTime now, out string error)
    {
        if (Transport != WizardTransport.Https)
        {
            error = string.Empty;
            return true;
        }

        return HttpsCertificateRules.TryValidate(HttpsThumbprint, source, now, out error);
    }
}
