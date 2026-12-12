// src/Ecr.Api/Security/LoginRateLimiting.cs

using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Ecr.Api.Auth;
using Ecr.Api.Errors;
using Ecr.Api.Middleware;
using Ecr.Application.Common;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Security;

/// <summary>
/// Обмеження частоти на анонімні ДОРОГІ шляхи (<c>S-10</c>).
/// </summary>
/// <remarks>
/// ⛔ Предмет. <c>POST /api/v1/login/local</c> анонімний і коштує 200 000
/// ітерацій PBKDF2 — причому й для НЕІСНУЮЧОГО імені: там навмисний
/// <c>Decoy</c>-хеш, щоб відповідь не розрізняла «немає такого» і «не той
/// пароль». Тобто вартість запиту не залежить від того, чи вгадав нападник хоч
/// щось. Блокування облікового запису (<c>ФВ-6.4a</c>) тут не рятує: воно
/// захищає ОБЛІКОВКУ, а процесор сервера з'їдають спроби під іменами, яких
/// немає, і жодне блокування на них не спрацьовує.
///
/// ⚠ Обмежувач входу — глобальний (<c>GlobalLimiter</c>) за префіксом шляху:
/// межа лишається в одному файлі поруч із поясненням. Middleware стоїть ПІСЛЯ
/// автентифікації (цього вимагає межа пошуку за користувачем,
/// <see cref="SearchRateLimitPolicy"/>); для анонімного входу без cookie це
/// лише кілька перевірок у пам'яті, тож PBKDF2 однаково не починається.
///
/// ⚠ Вікно фіксоване (одна хвилина) і черги немає (<c>QueueLimit = 0</c>):
/// черга під атакою — це пам'ять, яку нападник наповнює безкоштовно.
/// </remarks>
public static class LoginRateLimiting
{
    /// <summary>Скільки спроб входу з однієї адреси дозволено за хвилину.</summary>
    /// <remarks>
    /// ⛔ Було 10, і це ламало ЗАКОННЕ використання. За корпоративним NAT усі
    /// користувачі майданчика приходять з однієї зовнішньої адреси: зміна на
    /// заводі — 30 операторів заходять протягом кількох хвилин, — і з
    /// одинадцятого починаються відмови. Знайшов це не аудит, а набір
    /// <c>tools/e2e-stand.ps1</c>: він логіниться 23 рази і падав на
    /// одинадцятому. Набір не атакує — він стискає в часі звичайну поведінку,
    /// і рівно це робить прохідна на початку зміни.
    ///
    /// ⚠ Межа НЕ захищає обліковий запис — це робить окремий і незайманий
    /// механізм блокування (<c>ФВ-6.4a</c>). Її єдина мета — не дати
    /// АНОНІМНОМУ джерелу вичерпати процесор: кожна спроба коштує 200 000
    /// ітерацій PBKDF2-HMAC-SHA256 навіть під іменем, якого не існує.
    /// Тому число обирається не «на око, щоб пролізло», а з ціни хвилини:
    ///
    /// <list type="bullet">
    /// <item><b>Замір</b> (<c>Rfc2898DeriveBytes.Pbkdf2</c>, 200 000,
    /// SHA-256, 32 байти; .NET 10, 12 ядер, машина під навантаженням):
    /// <b>96.6 мс</b> на один хеш, тобто ≈0.1 с одного ядра на спробу.</item>
    /// <item><b>Було, 10/хв</b> — 0.97 с CPU/хв = <b>1.6 %</b> одного ядра з
    /// адреси. Дешево, але ціною відмови в обслуговуванні своїм же.</item>
    /// <item><b>Стало, 60/хв</b> — 5.8 с CPU/хв = <b>9.7 %</b> одного ядра з
    /// адреси. Десять різних адрес на стелі = 58 с CPU/хв ≈ одне ядро з
    /// дванадцяти: межа лишається межею.</item>
    /// <item><b>Чому не 120</b> — 19.3 % ядра з адреси, тобто п'ять адрес
    /// з'їдають ціле ядро, і стеля перестає бути стелею.</item>
    /// <item><b>Чому 60, а не рівно під потребу (30–40)</b> — щоб не
    /// повертатися до цього числа втретє: прохідна дає 30 входів, плюс
    /// помилки набору пароля, плюс повторні входи після виходу. 60 покриває
    /// це з запасом і коштує менше десятої частини ядра.</item>
    /// </list>
    ///
    /// ⚠ Межа за адресою в принципі не спиняє нападника з багатьма адресами —
    /// вона обмежує, скільки може з'їсти ОДНЕ джерело. Підняття з 10 до 60
    /// множить стелю одного джерела на шість, а не знімає її.
    ///
    /// ⚠ Значення перевизначається ключем
    /// <c>Security:RateLimit:LoginPermitPerMinute</c> (<c>appsettings.json</c>);
    /// тут — дефолт, який їде в продукт. Піднімати межу лише в конфігурації
    /// стенда було б гірше за дефект: стенд перестав би ганяти ту
    /// конфігурацію, що в проді.
    /// </remarks>
    public const int DefaultLoginPermitPerMinute = 60;

    /// <summary>Скільки входів Windows (<c>login/windows</c>) дозволено з однієї адреси за хвилину (PERF-07).</summary>
    /// <remarks>
    /// ⛔ Було: <c>login/windows</c> ділив з <c>login/local</c> одне вікно <see cref="DefaultLoginPermitPerMinute"/>
    /// (60/хв на адресу). За NAT, проксі без довіреного <c>X-Forwarded-For</c> або RDS/Citrix усі користувачі
    /// майданчика мають одну адресу: 1000 людей о 9:00 впускалися ≥ 17 хв, решта діставала 429 (аудит PERF1000).
    ///
    /// ⚠ Чому для Windows межа вища. Межа входу існує через PBKDF2 (≈0,1 с ядра на спробу, <see cref="DefaultLoginPermitPerMinute"/>).
    /// Вхід Windows PBKDF2 не виконує зовсім: запит уже пройшов Negotiate (Kerberos), у базі — один пошук
    /// користувача, а пароля, який можна вгадувати, немає. Тож це не вектор підбору пароля; межа лишається лише
    /// запобіжником від шторму запитів з одного джерела.
    ///
    /// ⚠ 600/хв: 1000 користувачів з однієї адреси входять за ~1,7 хв. Відхилені Negotiate-запити (401-виклик) теж
    /// рахуються, і це нормально: виклик — дешевий. Розділ окремий від <c>login/local</c>: шторм Windows-входів не
    /// з'їдає вікно локального входу (і навпаки), а межа <c>login/local</c> (60/хв) лишається незмінною.
    /// </remarks>
    public const int DefaultWindowsLoginPermitPerMinute = 600;

    /// <summary>Ключ конфігурації: межа входів Windows за хвилину з однієї адреси (PERF-07).</summary>
    public const string WindowsLoginPermitKey = "Security:RateLimit:WindowsLoginPermitPerMinute";

    /// <summary>Шлях входу Windows (Negotiate).</summary>
    public const string WindowsLoginPath = "/api/v1/login/windows";

    /// <summary>Префікс розділу входів Windows — щоб не збігтися з розділом <c>login/local</c> тієї самої адреси.</summary>
    private const string WindowsLoginPartitionPrefix = "login-windows:";

    /// <summary>Префікс шляхів входу; друге, що обмежує глобальний обмежувач, — <see cref="ChangePasswordPath"/>.</summary>
    /// <remarks>
    /// ⚠ Обидва входи, не лише локальний. <c>login/windows</c> вимагає
    /// Negotiate, тобто анонімним не є, але так само ходить у базу на кожен
    /// виклик; спільний префікс тримає правило одним, а не двома, що розійдуться.
    /// </remarks>
    public const string LoginPathPrefix = "/api/v1/login";

    /// <summary>Шлях зміни власного пароля — друге місце, де перевіряється пароль (S9).</summary>
    public const string ChangePasswordPath = "/api/v1/auth/change-password";

    /// <summary>Скільки спроб зміни пароля дозволено ОДНОМУ користувачеві за хвилину (S9).</summary>
    /// <remarks>
    /// ⛔ До S9 межа покривала лише <see cref="LoginPathPrefix"/>, а
    /// <c>change-password</c> теж коштує PBKDF2 (перевірка чинного пароля) і
    /// теж відповідає «підійшов / ні» — тобто відкритий сеанс (залишений
    /// браузер, викрадена cookie) був необмеженим оракулом пароля.
    ///
    /// ⚠ Розділ — КОРИСТУВАЧ, а не адреса: ендпоінт вимагає сеансу, і за
    /// корпоративним NAT межа на адресу різала б сусідів (той самий аргумент,
    /// що й у <see cref="SearchRateLimitPolicy"/>). Без ідентифікатора в
    /// заявці — розділ за адресою, щоб запит без сеансу не йшов повз межу.
    ///
    /// ⚠ 10/хв: людина міняє пароль раз, плюс кілька відмов політики довжини.
    /// Підбір чинного пароля зупиняє раніше блокування запису (п'ять хибних —
    /// ФВ-6.4a, спільний лічильник із входом); межа ж тримає ціну PBKDF2 і
    /// запити, що до лічильника не доходять.
    /// </remarks>
    public const int DefaultChangePasswordPermitPerMinute = 10;

    /// <summary>Ключ конфігурації: межа спроб за хвилину.</summary>
    private const string PermitKey = "Security:RateLimit:LoginPermitPerMinute";

    /// <summary>Ключ конфігурації: межа зміни пароля на користувача за хвилину.</summary>
    private const string ChangePasswordPermitKey = "Security:RateLimit:ChangePasswordPermitPerMinute";

    /// <summary>Префікс розділу зміни пароля — щоб не збігтися з розділами входу за адресою.</summary>
    private const string ChangePasswordPartitionPrefix = "change-password:";

    /// <summary>
    /// Ключ каталогу для подробиці відмови зміни пароля.
    /// </summary>
    /// <remarks>
    /// ⚠ Власний рядок, а не подробиця входу: та каже «з цієї адреси», а межа
    /// тут на КОРИСТУВАЧА. Записаний повним літералом — сторож
    /// <c>ErrorTitleCatalogTests</c> шукає саме літерал (див. <see cref="RejectionDetailKey"/>).
    /// </remarks>
    private const string ChangePasswordRejectionDetailKey = "err.ECR-REQ-0429.tooManyPasswordChanges";

    /// <summary>Запасна подробиця відмови зміни пароля — коли каталог недоступний.</summary>
    private const string ChangePasswordRejectionDetail =
        "Too many password change attempts. Try again later.";

    /// <summary>Скільки звітів CSP з однієї адреси дозволено за хвилину (<c>S14</c>).</summary>
    /// <remarks>
    /// ⚠ Ендпоінт звітів анонімний і дешевий (лише рядок журналу й лічильник, бази
    /// немає), тож межа не про процесор, а про ЖУРНАЛ: без неї одна вкладка з
    /// порушенням у циклі писала б рядок на кожен кадр. Число більше за вхід:
    /// одна сторінка легально дає кілька порушень за завантаження, а за
    /// корпоративним NAT адреса спільна для всього майданчика.
    /// </remarks>
    public const int DefaultCspReportPermitPerMinute = 120;

    /// <summary>Ключ конфігурації: межа звітів CSP за хвилину.</summary>
    private const string CspReportPermitKey = "Security:RateLimit:CspReportPermitPerMinute";

    /// <summary>Префікс розділу звітів CSP — щоб не збігтися з розділами входу за адресою.</summary>
    private const string CspReportPartitionPrefix = "csp-report:";

    /// <summary>
    /// Скільки анонімних читань під префіксами <see cref="AnonymousReadPrefixes"/>, що НЕ обслуговуються з пам'яті,
    /// дозволено з однієї адреси за хвилину (PSS-29).
    /// </summary>
    /// <remarks>
    /// ⛔ Що обмежується. Канонічні читання екрана входу — <c>GET /api/v1/public/bootstrap</c> і
    /// <c>GET /api/v1/ui-strings/{lang}</c> з публічною областю (<see cref="IsMemoryServedRead"/>) — межею НЕ
    /// рахуються: вони обслуговуються з пам'яті процесу (<c>UiStringCatalogStore</c>: ревізія — мемо 5 с, мови —
    /// 1 хв, зріз — до зміни ревізії, кожне читання з бази — один політ на ключ), тож база бачить сталу кількість
    /// читань незалежно від частоти запитів і кількості адрес. Межа на адресу там не захищала б нічого, зате
    /// (так і сталося, e2e RC #988) клала екран входу ВСІМ, хто ділить адресу: екран входу тягне 3–5 таких запитів
    /// (стан + каталог + зріз кожної мови для перемикача), тобто 120/хв вичерпувалися за ~25 відкриттів — офіс за
    /// NAT о 9:00 або проксі без довіреного <c>X-Forwarded-For</c> бачили «перевірте мережу».
    ///
    /// ⚠ Решта анонімних читань під тими ж префіксами (приватна область без входу, будь-яка інша форма) — під
    /// межею: законний клієнт їх не шле, а довести для кожної, що вона не йде в базу, дорожче, ніж обмежити.
    /// Відмова — голе 429 з <c>Retry-After</c>. Закриті <c>[Authorize]</c> маршрути сюди не доходять зовсім:
    /// <c>UseAuthorization</c> стоїть перед обмежувачем і відповідає 401 сам.
    ///
    /// ⚠ Лише АНОНІМНІ запити: автентифікований користувач за корпоративним NAT ділить адресу з усім майданчиком,
    /// і межа на адресу різала б робочі сеанси.
    /// </remarks>
    public const int DefaultAnonymousReadPermitPerMinute = 120;

    /// <summary>Префікси анонімних читань (PSS-29).</summary>
    public static readonly string[] AnonymousReadPrefixes = ["/api/v1/public", "/api/v1/ui-strings"];

    /// <summary>Публічний початковий стан екрана входу — обслуговується з пам'яті (PSS-29).</summary>
    public const string PublicBootstrapPath = "/api/v1/public/bootstrap";

    /// <summary>Префікс каталогу рядків.</summary>
    private const string UiStringsPath = "/api/v1/ui-strings";

    /// <summary>Літеральні сегменти маршрутів каталогу, що НЕ є кодом мови (усі закриті входом).</summary>
    private static readonly string[] UiStringsLiteralSegments = ["coverage", "export.csv", "import"];

    /// <summary>Ключ конфігурації: межа анонімних читань за хвилину.</summary>
    public const string AnonymousReadPermitKey = "Security:RateLimit:AnonymousReadPermitPerMinute";

    /// <summary>Префікс розділу анонімних читань — щоб не збігтися з розділами входу за адресою.</summary>
    private const string AnonymousReadPartitionPrefix = "anon-read:";

    /// <summary>Скільки анонімних проб <c>/health/ready</c> з однієї адреси дозволено за хвилину (P1-03).</summary>
    /// <remarks>
    /// ⛔ P1-03 (AUDIT-2026-10-09b): <c>/health/ready</c> анонімний навмисно (моніторинг,
    /// балансувальник, <c>deploy-ecr.ps1</c>), але кожна проба запускала важкі перевірки,
    /// кожну у власному scope і з'єднанні: цикл <c>curl</c> вичерпував пул з'єднань для всіх
    /// користувачів. Кеш результатів (<c>HealthResultCache</c>) гасить підсилення, межа —
    /// саму частоту з одного джерела.
    ///
    /// ⚠ 60/хв — із запасом: <c>deploy-ecr.ps1</c> опитує раз на 3 с (20/хв), балансувальник
    /// і SCM — раз на 5–30 с. <c>/health/live</c> не обмежується: він не робить нічого.
    /// Відмова — голе 429 з <c>Retry-After</c>, як для CSP: каталог рядків — це база.
    /// </remarks>
    public const int DefaultHealthReadyPermitPerMinute = 60;

    /// <summary>Шлях анонімної проби готовності.</summary>
    public const string HealthReadyPath = "/health/ready";

    /// <summary>Ключ конфігурації: межа проб готовності за хвилину.</summary>
    private const string HealthReadyPermitKey = "Security:RateLimit:HealthReadyPermitPerMinute";

    /// <summary>Префікс розділу проб готовності — щоб не збігтися з розділами входу за адресою.</summary>
    private const string HealthReadyPartitionPrefix = "health-ready:";

    /// <summary>Розділ, у який складаються НЕобмежувані запити.</summary>
    private const string UnlimitedPartition = "unlimited";

    /// <summary>
    /// Код відмови.
    /// </summary>
    /// <remarks>
    /// ⛔ Було <c>ECR-AUTH-0423</c> («обліковку заблоковано») — бо родини
    /// <c>ECR-AUTH-0429</c> тоді не існувало, а завести її означало зачепити
    /// чотири файли й два сторожі (<c>ContractIntegrityTests</c> звіряє коди з
    /// таблицею §7 <c>02-contracts.md</c> в обидва боки,
    /// <c>ErrorTitleCatalogTests</c> — заголовок і <c>messageKey</c> із
    /// <c>09-seed.sql</c>). Позичений код БРЕХАВ: заголовок із каталогу казав
    /// «The account is locked.», хоча межу вичерпала адреса, а обліковку ніхто
    /// не блокував — і не міг, бо межа ріже до того, як стане відомо, чи існує
    /// назване ім'я. Ціна не косметична: дзвінок у підтримку через блокування,
    /// якого немає, і адміністратор, що «розблоковує» незаблоковане.
    ///
    /// ⚠ Тепер родина заведена як належить — див.
    /// <see cref="ErrorCodes.TooManyLoginAttempts"/>: 423 — про ОБЛІКОВКУ
    /// (минає розблокуванням), 429 — про АДРЕСУ (минає сама, строк — у
    /// <c>Retry-After</c>). Дія користувача різна, тому й коди різні.
    /// </remarks>
    public const string RejectionCode = ErrorCodes.TooManyLoginAttempts;

    /// <summary>Ключ каталогу для подробиці відмови.</summary>
    /// <remarks>
    /// ⚠ Записаний ПОВНИМ літералом, а не складений із
    /// <c>UiStringResolver.ErrorKeyPrefix</c> і <see cref="RejectionCode"/>.
    /// Причина не стильова: сторож
    /// <c>ErrorTitleCatalogTests.Кожен_messageKey_із_коду_заведено_в_сіді</c>
    /// шукає в джерелах саме рядковий літерал, що починається з префікса
    /// <c>err.</c>, — складений із частин ключ він не побачив би, і рядок,
    /// забутий у сіді, проліз би мовчки.
    ///
    /// ⚠ І назвати цей префікс у коментарі В ЛАПКАХ теж не можна: сторож
    /// дивиться на текст файлу, а не на дерево розбору, тож згадка в
    /// XML-документації читається ним як ще один кидок — і вимагає рядка сіду
    /// під ключ <c>err.…</c>, якого не існує. Перевірено: саме так він і
    /// почервонів на першому ж прогоні цієї правки.
    /// </remarks>
    private const string RejectionDetailKey = "err.ECR-AUTH-0429.tooManyAttempts";

    /// <summary>
    /// Запасна подробиця відмови — коли каталог недоступний.
    /// </summary>
    /// <remarks>
    /// ⚠ Англійською, а не українською, як більшість запасних речень у цьому
    /// коді: ті призначені підмінятися каталогом, а це доїде до користувача як
    /// є, якщо база під тиском не відповість. Мова збірки — <c>en</c>
    /// (<c>ФВ-14.9</c>), української серед мов продукту немає.
    ///
    /// ⛔ Не каже про блокування обліковки ЖОДНИМ словом — це та сама неправда,
    /// що й у позиченому коді, лише другим рядком плашки.
    /// </remarks>
    private const string RejectionDetail =
        "Too many sign-in attempts from this address. Try again later.";

    /// <summary>Тип вмісту відповіді про відмову.</summary>
    private const string ProblemJson = "application/problem+json";

    /// <summary>Налаштування серіалізації — ті самі, що в обробнику помилок.</summary>
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Реєструє обмежувач частоти.</summary>
    /// <param name="services">Колекція служб.</param>
    /// <param name="configuration">Конфігурація застосунку.</param>
    /// <returns>Та сама колекція.</returns>
    public static IServiceCollection AddEcrRateLimiting(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var permitPerMinute = configuration.GetValue(PermitKey, DefaultLoginPermitPerMinute);
        var windowsPermitPerMinute = configuration.GetValue(
            WindowsLoginPermitKey, DefaultWindowsLoginPermitPerMinute);
        var changePasswordPermit = configuration.GetValue(
            ChangePasswordPermitKey, DefaultChangePasswordPermitPerMinute);
        var cspReportPermit = configuration.GetValue(
            CspReportPermitKey, DefaultCspReportPermitPerMinute);
        var healthReadyPermit = configuration.GetValue(
            HealthReadyPermitKey, DefaultHealthReadyPermitPerMinute);
        var anonymousReadPermit = configuration.GetValue(
            AnonymousReadPermitKey, DefaultAnonymousReadPermitPerMinute);

        // S1-01: адреса клієнта за проксі — найправіший недовірений запис X-Forwarded-For.
        var clientAddress = ForwardedClientAddress.FromConfiguration(configuration);

        // PSS-24: журнал входів бере ту саму адресу клієнта, що й межа (див. `AuthController.RemoteIp`).
        services.AddSingleton(clientAddress);

        // Системна межа проб транспорту — не в глобальному обмежувачі: той рахує і ВІДХИЛЕНІ запити, а квота
        // мусить витрачатися лише прийнятими політикою користувача (див. SmtpTestQuotaMiddleware).
        services.AddSingleton<SmtpTestSystemQuota>();
        services.AddSingleton<DocumentRecalculateQuota>(); // межа перерахунку документа: власний лічильник із поверненням при відмові
        services.AddSingleton<DocumentValidateBudget>(); // огляд #1078 (2): спільний лічильник validate/revalidate
        services.AddSingleton<ImportPreviewGate>(); // AN-123: межа розборів перегляду імпорту — у дії, після прив'язки тіла
        services.AddSingleton<LoginFailureThrottle>(); // WEB-1: межа невдалих входів на пару «ім'я + адреса» — у дії входу

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                // PERF-07: вхід Windows — окремий розділ і вища межа (без PBKDF2, не вектор підбору пароля).
                if (context.Request.Path.Equals(WindowsLoginPath, StringComparison.OrdinalIgnoreCase)
                    || context.Request.Path.Equals(WindowsLoginPath + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return PerMinute(
                        WindowsLoginPartitionPrefix + clientAddress.KeyOf(context), windowsPermitPerMinute);
                }

                if (context.Request.Path.StartsWithSegments(LoginPathPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return PerMinute(clientAddress.KeyOf(context), permitPerMinute);
                }

                if (IsCspReport(context))
                {
                    return PerMinute(
                        CspReportPartitionPrefix + clientAddress.KeyOf(context), cspReportPermit);
                }

                if (IsHealthReady(context))
                {
                    return PerMinute(
                        HealthReadyPartitionPrefix + clientAddress.KeyOf(context), healthReadyPermit);
                }

                if (IsChangePassword(context))
                {
                    return PerMinute(ChangePasswordKey(context, clientAddress), changePasswordPermit);
                }

                // PSS-29: канонічні читання екрана входу — з пам'яті, межа їм не потрібна (див. дефолт межі).
                if (IsAnonymousRead(context) && !IsMemoryServedRead(context))
                {
                    return PerMinute(
                        AnonymousReadPartitionPrefix + clientAddress.KeyOf(context), anonymousReadPermit);
                }

                return RateLimitPartition.GetNoLimiter(UnlimitedPartition);
            });

            // ⚠ Відмова одна на глобальний обмежувач, тож код і подробиця
            // обираються за шляхом: 0429 входу каже про АДРЕСУ, а межа зміни
            // пароля — на користувача (ECR-REQ-0429, «забагато запитів»).
            //
            // ⚠ Звіти CSP — голе 429 із `Retry-After`, без тіла: `RejectAsync` ходить
            // у каталог рядків (тобто в базу), а це анонімний шлях скидання
            // навантаження, і браузер тіла однаково не читає. Те саме для
            // `/health/ready` (P1-03): відмова, що йде в базу, з'їла б економію межі.
            options.OnRejected = static (rejection, ct) =>
            {
                if (IsCspReport(rejection.HttpContext) || IsHealthReady(rejection.HttpContext)
                    || IsAnonymousRead(rejection.HttpContext))
                {
                    return RejectBare(rejection);
                }

                return IsChangePassword(rejection.HttpContext)
                    ? new ValueTask(RejectAsync(
                        rejection, ErrorCodes.TooManyRequests,
                        ChangePasswordRejectionDetailKey, ChangePasswordRejectionDetail, ct))
                    : new ValueTask(RejectAsync(rejection, RejectionCode, RejectionDetailKey, RejectionDetail, ct));
            };

            // Межа пошуку (BE-19) — іменована політика: їй потрібен користувач,
            // тобто вона діє лише після автентифікації (див. `Program.cs`).
            options.AddPolicy<string, SearchRateLimitPolicy>(SearchRateLimitPolicy.PolicyName);
            options.AddPolicy<string, SmtpTestRateLimitPolicy>(SmtpTestRateLimitPolicy.PolicyName);
            options.AddPolicy<string, SourceTestRateLimitPolicy>(SourceTestRateLimitPolicy.PolicyName); // P-1126-SRCCRED
            options.AddPolicy<string, DocumentValidateRateLimitPolicy>(DocumentValidateRateLimitPolicy.PolicyName); // P1-08
            options.AddPolicy<string, TableDiscussionPostRateLimitPolicy>(TableDiscussionPostRateLimitPolicy.PolicyName); // S-6
            options.AddPolicy<string, DocumentExportRateLimitPolicy>(DocumentExportRateLimitPolicy.PolicyName); // PT-6
            options.AddPolicy<string, TemplateImportRateLimitPolicy>(TemplateImportRateLimitPolicy.PolicyName); // TPLPKG
        });

        return services;
    }

    /// <summary>Фіксоване хвилинне вікно без черги — однакове для входу й зміни пароля.</summary>
    private static RateLimitPartition<string> PerMinute(string key, int permit)
        => RateLimitPartition.GetFixedWindowLimiter(
            key,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            });

    /// <summary>Чи запит — зміна власного пароля.</summary>
    private static bool IsChangePassword(HttpContext context)
        => context.Request.Path.Equals(ChangePasswordPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Чи запит — звіт CSP (<c>S14</c>).</summary>
    private static bool IsCspReport(HttpContext context)
        => context.Request.Path.Equals(
            Controllers.CspReportController.RoutePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Чи запит — анонімне читання публічного початкового стану чи каталогу рядків (PSS-29).</summary>
    /// <remarks>
    /// ⚠ Обмежувач стоїть ПІСЛЯ автентифікації (див. опис класу): автентифікований запит сюди не потрапляє.
    /// </remarks>
    internal static bool IsAnonymousRead(HttpContext context)
        => (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
           && context.User.Identity?.IsAuthenticated != true
           && AnonymousReadPrefixes.Any(
               prefix => context.Request.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Чи запит — канонічне читання екрана входу, яке обслуговується з пам'яті процесу (PSS-29).
    /// </summary>
    /// <remarks>
    /// ⛔ Канонічні рівно ті форми, що їх шле клієнт і що за побудовою не множать записів кешу:
    /// <list type="bullet">
    /// <item><c>/api/v1/public/bootstrap</c> — дія без параметрів, будь-який рядок запиту ігнорується;</item>
    /// <item><c>/api/v1/ui-strings/{lang}</c> з <c>scope</c> відсутнім або <c>public</c> — невідома мова
    /// обслуговується записом мови за замовчуванням (L1-02), тож вигадані мови нових ключів не дають.</item>
    /// </list>
    /// ⚠ Межа між «з пам'яті» і «під межею» — ФОРМА запиту, а не стан кешу в мить запиту: стан кешу
    /// недетермінований (вікно ревізії щойно сплило), а форма — ні. Холодний ключ однаково коштує базі одне
    /// читання на ключ, хоч скільки запитів прийде (один політ, <c>UiStringCatalogStore</c>).
    /// </remarks>
    /// <param name="context">Запит.</param>
    public static bool IsMemoryServedRead(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var request = context.Request;

        if (request.Path.Equals(PublicBootstrapPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!request.Path.StartsWithSegments(UiStringsPath, StringComparison.OrdinalIgnoreCase, out var rest))
        {
            return false;
        }

        // Рівно один сегмент — код мови: `/en`, але не `/`, `/en/`, `/en/key`.
        var tail = rest.Value;
        if (tail is null || tail.Length < 2 || tail.IndexOf('/', 1) >= 0)
        {
            return false;
        }

        if (UiStringsLiteralSegments.Contains(tail[1..], StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var scope = request.Query["scope"];
        return scope.Count == 0
               || (scope.Count == 1 && string.Equals(scope[0], "public", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Чи запит — проба готовності (P1-03).</summary>
    private static bool IsHealthReady(HttpContext context)
        => context.Request.Path.StartsWithSegments(HealthReadyPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>429 без тіла, з <c>Retry-After</c>.</summary>
    private static ValueTask RejectBare(OnRejectedContext rejection)
    {
        var response = rejection.HttpContext.Response;
        response.StatusCode = StatusCodes.Status429TooManyRequests;

        if (rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Розділ зміни пароля: користувач із заявки, без неї — адреса.</summary>
    /// <remarks>
    /// ⚠ Обмежувач стоїть ПІСЛЯ автентифікації (див. опис класу), тож заявка
    /// тут уже є. Ідентифікатор — наш <c>UserId</c>, а не ім'я: ім'я не
    /// міняється, але саме Id — ключ усього аудиту (D-86).
    /// </remarks>
    private static string ChangePasswordKey(HttpContext context, ForwardedClientAddress clientAddress)
    {
        var userId = context.User.FindFirstValue(AuthenticationSetup.UserIdClaim);

        return string.IsNullOrEmpty(userId)
            ? ChangePasswordPartitionPrefix + "ip:" + clientAddress.KeyOf(context)
            : ChangePasswordPartitionPrefix + "user:" + userId;
    }

    /// <summary>
    /// Відповідь 429: <c>Retry-After</c> і <c>problem+json</c> із заданим кодом.
    /// </summary>
    /// <remarks>
    /// ⚠ Спільна для всіх політик: форма відмови одна, різняться лише код і подробиця.
    /// </remarks>
    internal static async Task RejectAsync(
        OnRejectedContext rejection, string code, string detailKey, string detailFallback, CancellationToken ct)
    {
        var context = rejection.HttpContext;
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;

        // ⚠ `Retry-After` — не косметика: без нього клієнт (і будь-який
        // скрипт розгортання) може лише вгадувати, коли повторити, і
        // типово вгадує «зараз», тобто продовжує те саме навантаження.
        if (rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture);
        }

        await WriteProblemAsync(context, code, detailKey, detailFallback, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Відповідь 429 межі невдалих входів пари «ім'я + адреса» (<see cref="LoginFailureThrottle"/>, WEB-1).
    /// </summary>
    /// <param name="context">Запит входу.</param>
    /// <param name="retryAfter">Коли пара знову отримає спроби.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Байт у байт та сама форма, що й відмова межі частоти за адресою (код, ключ, подробиця, <c>Retry-After</c>):
    /// для клієнта це один стан — «з цієї адреси забагато спроб, зачекайте», — і жодним словом не про обліковку,
    /// бо межа діє однаково і на ім'я, якого немає.
    /// </remarks>
    internal static async Task WriteTooManyLoginFailuresAsync(HttpContext context, TimeSpan retryAfter, CancellationToken ct)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            .ToString(CultureInfo.InvariantCulture);

        await WriteProblemAsync(context, RejectionCode, RejectionDetailKey, RejectionDetail, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Пише <c>problem+json</c> тієї самої форми, що й решта відмов.
    /// </summary>
    /// <remarks>
    /// ⛔ Порожнє тіло на 429 означало б, що клієнт не може ні показати
    /// причину, ні звірити випадок із логом: <c>correlationId</c> — єдине, за
    /// чим це робиться. Тому тут будується той самий
    /// <see cref="EcrProblemDetails"/> і тими самими налаштуваннями
    /// серіалізації, а не «щось схоже» руками.
    ///
    /// ⚠ Чому НЕ через <c>ExceptionHandlingMiddleware</c> (кидком винятку).
    /// Причина вже НЕ в тому, що в його <c>Map</c> немає арма на 429 — арм
    /// заведено разом із кодом. Причина в тому, що це шлях СКИДАННЯ
    /// навантаження: обмежувач глобальний і спрацьовує до <c>UseRouting</c>,
    /// а кидок винятку провів би відхилений запит крізь увесь конвеєр — тобто
    /// коштував би рівно того, задля економії чого межа й існує. Арм у
    /// <c>Map</c> лишається страхувальною сіткою для синхронного шляху, який
    /// колись кине цей код сам.
    /// </remarks>
    private static async Task WriteProblemAsync(
        HttpContext context, string code, string detailKey, string detailFallback, CancellationToken ct)
    {
        var correlationId = context.Items.TryGetValue(CorrelationIdMiddleware.ItemKey, out var raw)
            ? raw as string ?? string.Empty
            : string.Empty;

        var problem = new EcrProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = await ResolveAsync(
                context, UiStringResolver.ErrorKeyPrefix + code, code).ConfigureAwait(false),
            Detail = await ResolveAsync(context, detailKey, detailFallback).ConfigureAwait(false),
            Type = $"https://ecr.example.com/errors/{code}",
            Instance = context.Request.Path,
            ErrorCode = code,
            CorrelationId = correlationId,
        };

        problem.Extensions["errorCode"] = code;
        problem.Extensions["correlationId"] = correlationId;

        // ⚠ Клієнт (`ErrorAlert`, рішення 2026-09-20) показує подробицю лише
        // тоді, коли сервер позначив її ключем каталогу; без ключа користувач
        // бачив би самий заголовок «Too many requests» (S9).
        problem.Extensions["messageKey"] = detailKey;

        context.Response.ContentType = ProblemJson;

        await JsonSerializer
            .SerializeAsync(context.Response.Body, problem, SerializerOptions, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Текст каталогу за ключем; будь-який збій — запасне значення.</summary>
    /// <remarks>
    /// ⛔ Ковтається БУДЬ-ЯКА помилка каталогу. Це шлях СКИДАННЯ навантаження:
    /// якщо база під тиском не відповідає, похід за перекладом кине вдруге — і
    /// клієнт замість <c>problem+json</c> отримав би обірване з'єднання рівно
    /// тоді, коли система й так у найгіршому стані. Той самий аргумент, що в
    /// <c>ExceptionHandlingMiddleware.LocalizedTitleAsync</c>.
    /// </remarks>
    private static async Task<string> ResolveAsync(HttpContext context, string key, string fallback)
    {
        try
        {
            var catalog = context.RequestServices.GetService<IUiStringCatalog>();
            var currentUser = context.RequestServices.GetService<ICurrentUser>();

            if (catalog is null || currentUser is null)
            {
                return fallback;
            }

            var strings = await catalog
                .GetAsync(currentUser.Language, context.RequestAborted)
                .ConfigureAwait(false);

            var text = UiStringResolver.Resolve(strings, key);

            // Ключа немає ніде — резолвер повертає сам ключ; показувати його
            // користувачеві гірше, ніж запасне речення.
            return string.Equals(text, key, StringComparison.Ordinal) ? fallback : text;
        }
#pragma warning disable CA1031 // Причина — у ⛔ вище: відмова каталогу не має права зірвати відповідь про відмову.
        catch (Exception)
#pragma warning restore CA1031
        {
            return fallback;
        }
    }
}
