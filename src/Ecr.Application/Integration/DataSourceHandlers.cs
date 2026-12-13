// src/Ecr.Application/Integration/DataSourceHandlers.cs
using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Integration;

/// <summary>
/// Джерело даних — рядок екрана конфігуратора (<c>BE-21</c>, ФВ-14.3).
/// </summary>
/// <remarks>
/// ⛔ Значення секрету тут немає: рішення людини на <c>Q15-06</c> — джерела
/// ходять під Windows-автентифікацією службового облікового запису, сховища
/// секретів у застосунку немає. <see cref="HasSecret"/> лишається ознакою
/// стану СЕРЕДОВИЩА: <c>true</c> означає, що секрет під це джерело все-таки
/// заданий у конфігурації процесу, і адміністратор має це бачити, не бачачи
/// значення.
/// <para>
/// ⛔ P-1126-SRCCRED: облікові дані джерела, задані адміністратором, видно ЛИШЕ як <see cref="AuthMode"/>,
/// <see cref="UserName"/> (не секрет) і <see cref="HasPassword"/>. Ні пароля, ні блоба, ні довжини, ні «маски»
/// фіксованої довжини — сторож <c>DataSourceCredentialContractTests</c> перевіряє це рефлексією.
/// </para>
/// </remarks>
public sealed record DataSourceView(
    int Id,
    string Code,
    IReadOnlyDictionary<string, string> NameL10n,
    ExternalTransport Transport,
    string Endpoint,
    string? SecondaryEndpoint,
    string? Catalog,
    int MaxParallel,
    bool IsActive,
    bool HasSecret,
    int SourceEntities,
    int CollectionSchedules,
    string RowVersion,
    SourceAuthMode AuthMode,
    string? UserName,
    bool HasPassword,
    SourceCredentialsState CredentialsState,
    DateTime? CredentialsRejectedAt);

/// <summary>
/// Стан облікових даних джерела для значка в переліку (P-1126-SRCCRED, R-03) — без розшифрування пароля.
/// </summary>
/// <remarks>
/// ⚠ <see cref="Unreadable"/> видно без <c>Unprotect</c> лише в одному випадку: UserPassword без блоба. Блоб, який не
/// розшифровується (кільце ключів після відновлення бази), перелік не бачить — його показує перевірка з'єднання
/// (<c>credentialsUnreadable</c>).
/// </remarks>
public enum SourceCredentialsState
{
    /// <summary>Windows або UserPassword без відмови.</summary>
    Ok = 0,

    /// <summary>Джерело відхилило збережений пароль; збір і перевірка за id зупинені до заміни пароля.</summary>
    Rejected = 1,

    /// <summary>UserPassword, а пароля немає — треба ввести заново.</summary>
    Unreadable = 2,
}

/// <summary>Наслідок перевірки з'єднання; <c>Entities</c> — розмір каталогу джерела.</summary>
/// <remarks>
/// ⛔ <c>Error</c> — НОРМАЛІЗОВАНА категорія відмови
/// (<see cref="TestDataSourceConnectionHandler.FailureCategories"/>), а не текст
/// винятку транспорту (<c>S3</c> аудиту безпеки). Сирий текст розрізняв
/// «connection refused», «timeout», «TLS» і тексти чужого сервера — тобто
/// перетворював кнопку «перевірити» на сканер внутрішньої мережі. Сирий текст
/// лишається лише в серверному журналі.
/// </remarks>
/// <param name="Ok">Чи джерело відповіло.</param>
/// <param name="Error">Категорія відмови; <c>null</c> — успіх.</param>
/// <param name="Entities">Розмір кореневого каталогу джерела.</param>
/// <param name="MessageKey">Ключ каталогу з причиною відмови.</param>
/// <param name="TimeoutSeconds">
/// Лише для відмови за дедлайном перевірки (<c>integration.test.timeout</c>): за скільки секунд джерело не відповіло
/// (<c>Sources:TestTimeoutSeconds</c>); інакше <c>null</c>.
/// </param>
public sealed record DataSourceTestResult(
    bool Ok, string? Error, int Entities, string? MessageKey = null, int? TimeoutSeconds = null);

/// <summary>
/// Перелік джерел. Право <c>Integration.View</c> або <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ <c>Integration.View</c> — одне з восьми прав, які сід видавав і які не
/// перевіряв ЖОДЕН обробник (<c>BE-28</c>). Це його перший викликач: право,
/// яке можна видати й яке нічого не відкриває, — брехня в матриці доступу.
/// </remarks>
public sealed class ListDataSourcesHandler(
    IDataSourceStore store, ISecretProvider secrets, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Право на перегляд конфігурації інтеграції (`02-contracts.md` §9).</summary>
    public const string Permission = "Integration.View";

    /// <summary>Віддає джерела разом із тим, що на них спирається.</summary>
    public async Task<IReadOnlyList<DataSourceView>> HandleAsync(CancellationToken ct)
    {
        // `Integration.Manage` включає `Integration.View`: хто заводить і тестує
        // з'єднання, мусить бачити їхній перелік (інакше екран «New connection» над 403).
        await PermissionCheck.RequireAnyAsync(
            access, currentUser, [Permission, SaveDataSourceHandler.Permission], ct).ConfigureAwait(false);

        var rows = await store.ListAsync(ct).ConfigureAwait(false);

        return [.. rows.Select(row => ToView(row.Source, row.Usage, secrets))];
    }

    /// <summary>Рядок екрана: ознака секрету замість секрету.</summary>
    internal static DataSourceView ToView(DataSource source, DataSourceUsage usage, ISecretProvider secrets)
        => new(
            source.Id, source.Code, source.NameL10n.Values, source.Transport, source.Endpoint,
            source.SecondaryEndpoint, source.Catalog, source.MaxParallel, source.IsActive,

            // ⛔ Саме `is not null`, а не значення: запис віддається клієнтові як
            // є, і будь-яке поле, у яке потрапить `Find(...)`, виїде в перший же
            // `GET` (ФВ-6.11).
            // Порожнє ім'я (рядок із ручної правки бази) — «секрет не налаштовано», а не виняток на весь перелік.
            !string.IsNullOrWhiteSpace(source.SecretName) && secrets.Find(source.SecretName) is not null,
            usage.SourceEntities,
            usage.CollectionSchedules,
            Convert.ToBase64String(source.RowVersion),
            source.AuthMode,
            source.UserName,
            source.HasPassword,
            StateOf(source),
            source.CredentialsRejectedAt);

    /// <summary>Стан облікових даних без розшифрування.</summary>
    internal static SourceCredentialsState StateOf(DataSource source)
        => source.AuthMode != SourceAuthMode.UserPassword ? SourceCredentialsState.Ok
            : !source.HasPassword ? SourceCredentialsState.Unreadable
            : source.CredentialsRejectedAt is not null ? SourceCredentialsState.Rejected
            : SourceCredentialsState.Ok;

    /// <summary>
    /// Звіряє <c>If-Match</c> із версією рядка — той самий контракт, що в розкладах
    /// (<see cref="ListCollectionSchedulesHandler.RequireCurrentVersion"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Власна перевірка, а не токен EF: той ловить лише збіг у мілісекунди між
    /// читанням і записом ЦЬОГО запиту, а правку втрачають між двома відкритими
    /// шухлядами. Заголовка немає — <c>422</c>; версія чужа — <c>409</c>.
    /// </remarks>
    internal static void RequireCurrentVersion(DataSource source, string? ifMatch)
    {
        var expected = ListCollectionSchedulesHandler.NormalizeETag(ifMatch)
                       ?? throw Invalid(
                           "err.ECR-REQ-0422.dataSourceIfMatch",
                           "Запит на зміну з'єднання має нести заголовок If-Match зі значенням rowVersion.");

        var actual = Convert.ToBase64String(source.RowVersion);

        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.JobStateConflict,
                $"З'єднання «{source.Code}» змінили після того, як його прочитали.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0409.dataSourceChanged",
                    ["rowVersion"] = actual,
                });
        }
    }

    internal static async Task<DataSource> FindAsync(IDataSourceStore store, int id, CancellationToken ct)
        => await store.FindAsync(id, ct).ConfigureAwait(false)
           ?? throw new NotFoundException(
               ErrorCodes.SourceEntityNotFound, $"Джерела даних {id} не існує.",
               new Dictionary<string, object?>
               {
                   ["messageKey"] = "err.ECR-INT-0404.dataSource",
                   ["id"] = id.ToString(CultureInfo.InvariantCulture),
               });

    internal static BusinessRuleException Invalid(string messageKey, string message, string? code = null)
        => new(
            ErrorCodes.RequestInvalid, message,
            new Dictionary<string, object?> { ["messageKey"] = messageKey, ["code"] = code });
}

/// <summary>
/// Створення і зміна джерела. Право <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ Поля «секрет» у запиті немає (<c>Q15-06</c>). Ім'я секрету виводиться з
/// коду (<c>DataSource.&lt;CODE&gt;</c>) і лишається точкою розширення: якщо
/// секрет колись знадобиться, його задають змінною середовища
/// <c>ECR_Secrets__DataSource.&lt;CODE&gt;</c>, і жоден рядок API не міняється.
///
/// ⛔ Єдине поле, що стосується секрету, — <c>secretConfirmation</c> (S3): не
/// «задати секрет», а довести, що його знаєш, коли секрет, заданий у
/// середовищі, мав би поїхати на нову адресу. Значення лише звіряється і
/// ніде не зберігається.
/// </remarks>
public sealed partial class SaveDataSourceHandler(
    IDataSourceStore store,
    ISecretProvider secrets,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    IEndpointNetwork? network = null,
    ILogger<SaveDataSourceHandler>? logger = null,
    IDataSourceCredentialResolver? credentials = null,
    IEnumerable<IConnectionPoolReset>? pools = null)
{
    /// <summary>Negotiate-джерело збережено без allowlist хостів: службові облікові дані підуть на будь-який дозволений блок-листом хост.</summary>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Джерело {DataSource} з Windows-автентифікацією збережено без PiWebApi:AllowedHosts: адреса обмежена лише блок-листом.")]
    private static partial void LogNegotiateWithoutAllowlist(ILogger logger, string dataSource);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Джерело {DataSource} (PiSqlClient): адреса сервера поза PiWebApi:AllowedHosts; збережено, бо для SQL-транспорту це лише попередження.")]
    private static partial void LogSqlHostOutsideAllowlist(ILogger logger, string dataSource);

    /// <summary>Право на керування інтеграцією (`02-contracts.md` §9).</summary>
    public const string Permission = "Integration.Manage";

    /// <summary>Префікс імені секрету джерела в конфігурації процесу.</summary>
    public const string SecretNamePrefix = "DataSource.";

    /// <summary>
    /// Стеля паралельних звернень до одного джерела; типове значення — 4.
    /// </summary>
    /// <remarks>
    /// ⚠ Судження, не цифра з довідника: PI AF на надмірний паралелізм
    /// відповідає деградацією ВСІМ клієнтам, зокрема тим, що не наші.
    /// </remarks>
    public const int MaxParallelCeiling = 32;

    /// <summary>Тип події в журналі безпеки.</summary>
    public const string EventType = "DataSourceSaved";

    /// <summary>Тип події безпеки: облікові дані джерела замінено або стерто (P-1126-SRCCRED, R-14).</summary>
    public const string CredentialEventType = "DataSourceCredentialChanged";

    /// <summary>Ключ відмови: адреса змінюється, а секрет не підтверджено.</summary>
    public const string SecretReentryRequiredKey = "err.ECR-REQ-0422.dataSourceSecretReentryRequired";

    /// <summary>Ключ відмови: адреса Negotiate-джерела змінюється без явного підтвердження.</summary>
    public const string EndpointChangeUnconfirmedKey = "err.ECR-REQ-0422.dataSourceEndpointChangeUnconfirmed";

    /// <summary>Ключ відмови: адреса Sql / PiSqlClient — не рядок з'єднання (голе ім'я сервера).</summary>
    public const string NotConnectionStringKey = "err.ECR-REQ-0422.dataSourceEndpointNotConnectionString";

    /// <summary>SRC-1: драйвер ODBC чи DSN адреси PiSqlClient поза білим списком.</summary>
    public const string DriverNotAllowedKey = "err.ECR-REQ-0422.dataSourceEndpointDriverNotAllowed";

    /// <summary>Ключ відмови: значення в полі, якого транспорт не читає (Sql — запасна адреса, PiSqlClient — каталог).</summary>
    public const string FieldNotReadKey = "err.ECR-REQ-0422.dataSourceFieldNotRead";

    /// <summary>
    /// Поле, якого транспорт не читає, мусить бути порожнім: значення, яке ніхто не читає, не зберігається.
    /// </summary>
    /// <remarks>
    /// ⛔ Sql не має перемикання на запасну адресу (<c>EndpointFailover</c> — лише PiWebApi і PiSqlClient), а
    /// PiSqlClient не читає <c>Catalog</c> (база — <c>AF Database</c> у рядку з'єднання). Раніше обидва значення
    /// мовчки зберігалися, і людина думала, що вони діють. Відмова — і на правці з уже збереженим значенням:
    /// форма показує його лише для читання з поясненням і кнопкою очищення, тож нічого не зникає мовчки.
    /// </remarks>
    private static void RequireReadByTransport(ExternalTransport transport, string? spare, string? catalog, string code)
    {
        var field = transport switch
        {
            ExternalTransport.Sql when spare is { Length: > 0 } => "secondaryEndpoint",
            ExternalTransport.PiSqlClient when catalog is { Length: > 0 } => "catalog",
            _ => null,
        };

        if (field is null)
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.RequestInvalid,
            $"Транспорт {transport} не читає поле {field} джерела «{code}»: значення не зберігається, очистіть поле.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = FieldNotReadKey,
                ["field"] = field,
                ["code"] = code,
                ["transport"] = transport.ToString(),
            });
    }

    /// <summary>Заводить джерело; код має бути вільним.</summary>
    /// <remarks>
    /// <c>secretConfirmation</c> — значення секрету середовища під це джерело,
    /// лише коли він там заданий (див. <see cref="RequireSecretConfirmation"/>).
    /// Не зберігається.
    /// </remarks>
    public Task<DataSourceView> CreateAsync(
        string code,
        IReadOnlyDictionary<string, string>? name,
        ExternalTransport transport,
        string? endpoint,
        string? secondaryEndpoint,
        string? catalog,
        int? maxParallel,
        string? secretConfirmation,
        CancellationToken ct)
        => CreateAsync(
            code, name, transport, endpoint, secondaryEndpoint, catalog, maxParallel, secretConfirmation,
            SourceCredentialsInput.Unchanged, ct);

    /// <summary>Заводить джерело разом з обліковими даними (P-1126-SRCCRED).</summary>
    public async Task<DataSourceView> CreateAsync(
        string code,
        IReadOnlyDictionary<string, string>? name,
        ExternalTransport transport,
        string? endpoint,
        string? secondaryEndpoint,
        string? catalog,
        int? maxParallel,
        string? secretConfirmation,
        SourceCredentialsInput input,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var ecrCode = EcrCode.Create(code ?? string.Empty);
        var parsed = await ValidateAsync(
            ecrCode.Value, name, transport, endpoint, secondaryEndpoint, catalog, maxParallel, exceptId: null, ct)
            .ConfigureAwait(false);

        var plan = DataSourceCredentialRules.Decide(
            existing: null, transport, targetChanged: true, input, parsed.Endpoint, parsed.SecondaryEndpoint);

        // ⛔ Створення — теж прив'язка секрету до адреси: ім'я секрету виводиться
        // з КОДУ, і секрет, що лишився в середовищі після видаленого джерела,
        // інакше поїхав би на будь-яку адресу нового джерела з тим самим кодом.
        // ✎ R-05: UserPassword секрет середовища ігнорує повністю — підтверджувати нічого.
        if (plan.Mode == SourceAuthMode.Windows)
        {
            RequireSecretConfirmation(SecretNamePrefix + ecrCode.Value, secretConfirmation, ecrCode.Value);
        }

        var blob = ProtectPassword(plan);

        DataSource NewSource()
        {
            var created = new DataSource(
                ecrCode, parsed.Name, transport, parsed.Endpoint, SecretNamePrefix + ecrCode.Value);
            created.Configure(parsed.SecondaryEndpoint, Trim(catalog), parsed.MaxParallel);

            if (plan.Changed)
            {
                created.ReplaceCredentials(plan.Mode, plan.UserName, blob);
            }

            return created;
        }

        var source = NewSource();
        store.Add(source);

        // D8: створення з'єднання (адреса — SSRF-чутлива) лишає слід у журналі структурних
        // змін В ТІЙ САМІЙ транзакції, що й збереження.
        var attempt = 0;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ ent4 P2-2: стратегія повторів (EnableRetryOnFailure) повторює замикання після
            // транзієнтного збою. Якщо збій стався ПІСЛЯ SaveChanges (на журналі чи коміті),
            // транзакцію відкочено, а трекер уже вважає джерело збереженим (Unchanged, Id
            // відкоченої identity): повтор нічого б не вставив, записав би журнал про неіснуюче
            // з'єднання і відповів 201. Тому повтор забуває стан попередньої спроби і будує
            // джерело наново.
            if (attempt++ > 0)
            {
                store.Forget(source);
                source = NewSource();
                store.Add(source);
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.DataSourceType, source.Id, "Create",
                oldJson: null, newJson: IntegrationConfigAudit.Snapshot(source),
                reason: IntegrationConfigAudit.Reason("integrationAudit.dataSourceCreated", ("connection", source.Code)),
                innerCt).ConfigureAwait(false);

            await AuditCredentialsAsync(profile.UserId, source, plan, hadPassword: false, innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await AuditAsync(profile.UserId, new { id = source.Id, code = source.Code, created = true }, ct)
            .ConfigureAwait(false);
        ResetPools(plan);

        return ListDataSourcesHandler.ToView(source, new DataSourceUsage(0, 0), secrets);
    }

    /// <summary>Змінює джерело; код і ім'я секрету лишаються.</summary>
    /// <remarks>
    /// <c>secretConfirmation</c> — значення секрету середовища; обов'язкове, коли
    /// змінюється адреса (<see cref="DataSourceAddress.SameTarget"/>) джерела,
    /// під яке секрет заданий. Не зберігається й не пишеться нікуди.
    /// </remarks>
    public Task<DataSourceView> UpdateAsync(
        int id,
        IReadOnlyDictionary<string, string>? name,
        ExternalTransport transport,
        string? endpoint,
        string? secondaryEndpoint,
        string? catalog,
        int? maxParallel,
        bool isActive,
        string? ifMatch,
        string? secretConfirmation,
        bool confirmEndpointChange,
        CancellationToken ct)
        => UpdateAsync(
            id, name, transport, endpoint, secondaryEndpoint, catalog, maxParallel, isActive, ifMatch,
            secretConfirmation, confirmEndpointChange, SourceCredentialsInput.Unchanged, ct);

    /// <summary>Змінює джерело разом з обліковими даними (P-1126-SRCCRED, R-08/R-09).</summary>
    public async Task<DataSourceView> UpdateAsync(
        int id,
        IReadOnlyDictionary<string, string>? name,
        ExternalTransport transport,
        string? endpoint,
        string? secondaryEndpoint,
        string? catalog,
        int? maxParallel,
        bool isActive,
        string? ifMatch,
        string? secretConfirmation,
        bool confirmEndpointChange,
        SourceCredentialsInput input,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var source = await ListDataSourcesHandler.FindAsync(store, id, ct).ConfigureAwait(false);
        ListDataSourcesHandler.RequireCurrentVersion(source, ifMatch);

        var parsed = await ValidateAsync(
            source.Code, name, transport, endpoint, secondaryEndpoint, catalog, maxParallel, id, ct).ConfigureAwait(false);

        // ⛔ S3 аудиту безпеки: секрет середовища прив'язаний до ІМЕНІ джерела,
        // а не до адреси, і адаптери чіпляють його до будь-якої адреси, що
        // стоїть у рядку (`Authorization`, `Password`, `PWD`). Без цієї
        // перевірки право `Integration.Manage` означало «надішли службовий
        // секрет куди скажу»: PUT на чужий хост, потім «перевірити з'єднання».
        var addressChanged = !DataSourceAddress.SameTarget(
            source.Transport, source.Endpoint, source.SecondaryEndpoint,
            transport, parsed.Endpoint, parsed.SecondaryEndpoint);

        // ⛔ R-09: повторне введення пароля — РАНІШЕ за S3: збережений пароль не їде на нову ціль (адреса, транспорт,
        // логін), навіть коли адміністратор підтвердив зміну адреси.
        var plan = DataSourceCredentialRules.Decide(
            source, transport, addressChanged, input, parsed.Endpoint, parsed.SecondaryEndpoint);
        var hadPassword = source.HasPassword;

        // ✎ R-05: UserPassword ігнорує секрет середовища; доказ наміру — щойно введений пароль (Decide вимагає його на
        // новій цілі). S3 і підтвердження зміни адреси лишаються для Windows.
        if (addressChanged && plan.Mode == SourceAuthMode.Windows)
        {
            // ⛔ Negotiate-джерело (секрету немає або він «Negotiate») несе
            // облікові дані СЛУЖБОВОГО акаунта процесу: повторно вводити нічого,
            // тож доказом наміру є явне `confirmEndpointChange` (SSRF-аудит).
            // Джерело із секретом-заголовком — як і раніше, повторне введення (S3).
            if (!IsNegotiate(source.SecretName))
            {
                RequireSecretConfirmation(source.SecretName, secretConfirmation, source.Code);
            }
            else if (!confirmEndpointChange)
            {
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid,
                    $"Адреса джерела «{source.Code}» з Windows-автентифікацією змінюється: потрібне явне підтвердження.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = EndpointChangeUnconfirmedKey,
                        ["field"] = "confirmEndpointChange",
                        ["code"] = source.Code,
                    });
            }
        }

        // Старі значення — ДО зміни: після `Update` сутність їх уже не пам'ятає.
        var oldTransport = source.Transport;
        var oldEndpoint = source.Endpoint;
        var oldSecondary = source.SecondaryEndpoint;

        var before = IntegrationConfigAudit.Snapshot(source);
        var blob = ProtectPassword(plan);

        void Apply(DataSource target)
        {
            target.Update(parsed.Name, transport, parsed.Endpoint, isActive);
            target.Configure(parsed.SecondaryEndpoint, Trim(catalog), parsed.MaxParallel);

            if (plan.Changed)
            {
                target.ReplaceCredentials(plan.Mode, plan.UserName, blob);
            }
        }

        Apply(source);

        // D8: стан ДО і ПІСЛЯ — у журнал структурних змін, в одній транзакції зі збереженням.
        // Лише справжня зміна налаштувань з'єднання (ім'я/каталог без зміни знімка шуму не дають).
        var attempt = 0;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ ent4 P2-2: повтор після збою, що стався ПІСЛЯ SaveChanges, бачив би джерело
            // Unchanged з новими значеннями (у базі — відкочено до старих): нічого не зберіг би,
            // а журнал записав би зміну, якої немає. Тому повтор перечитує джерело з бази, знову
            // звіряє версію (If-Match: стан той самий, що перевірено вище) і застосовує зміну наново.
            if (attempt++ > 0)
            {
                store.Forget(source);
                source = await ListDataSourcesHandler.FindAsync(store, id, innerCt).ConfigureAwait(false);
                ListDataSourcesHandler.RequireCurrentVersion(source, ifMatch);
                before = IntegrationConfigAudit.Snapshot(source);
                Apply(source);
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // ⛔ R-14: подія облікових даних — ЗАВЖДИ при заміні чи стиранні, навіть коли знімок не змінився (новий
            // пароль на місці старого: hasPassword true → true).
            await AuditCredentialsAsync(profile.UserId, source, plan, hadPassword, innerCt).ConfigureAwait(false);

            var after = IntegrationConfigAudit.Snapshot(source);
            if (string.Equals(before, after, StringComparison.Ordinal))
            {
                return;
            }

            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.DataSourceType, source.Id, "Update",
                before, after,
                reason: IntegrationConfigAudit.Reason("integrationAudit.dataSourceChanged", ("connection", source.Code)),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ⛔ Стара й нова адреса — у журнал (S3/S20): без них журнал не
        // відповідав на питання «куди джерело дивилося вчора». Адреса не несе
        // секрету за побудовою — `RequireNoCredentials` відхиляє такі ДО запису.
        // Значення секрету (і підтвердження) сюди не потрапляє ніколи.
        await AuditAsync(
            profile.UserId,
            new
            {
                id,
                code = source.Code,
                isActive,
                oldTransport = oldTransport.ToString(),
                newTransport = transport.ToString(),
                oldEndpoint,
                newEndpoint = parsed.Endpoint,
                oldSecondaryEndpoint = oldSecondary,
                newSecondaryEndpoint = parsed.SecondaryEndpoint,
                addressChanged,
            },
            ct).ConfigureAwait(false);

        ResetPools(plan);

        var usage = await store.CountUsageAsync(id, ct).ConfigureAwait(false);

        return ListDataSourcesHandler.ToView(source, usage, secrets);
    }

    /// <summary>
    /// ⛔ R-20: після заміни чи стирання облікових даних пули драйверів процесу скидаються — з'єднання зі старим паролем
    /// не повертаються з пулу. Свідомо поза: пули чужих процесів.
    /// </summary>
    private void ResetPools(SourceCredentialPlan plan)
    {
        if (!plan.Changed)
        {
            return;
        }

        foreach (var pool in pools ?? [])
        {
            pool.Reset();
        }
    }

    /// <summary>
    /// Адреса з форми перевірки з'єднання проходить ТУ САМУ перевірку, що й при збереженні (§13.1 a): облікові дані в
    /// рядку, транспорт/поле, політика адреси. Без запису, без перевірки коду.
    /// </summary>
    /// <returns>Основна й запасна адреса після <c>Trim</c>.</returns>
    public async Task<(string Endpoint, string? SecondaryEndpoint)> ValidateConnectionAsync(
        string code, ExternalTransport transport, string? endpoint, string? secondaryEndpoint, string? catalog,
        CancellationToken ct)
    {
        var address = Trim(endpoint);
        var spare = Trim(secondaryEndpoint);

        if (!Enum.IsDefined(transport) || address is not { Length: > 0 and <= 400 } || spare is { Length: > 400 })
        {
            throw ListDataSourcesHandler.Invalid(
                "err.ECR-REQ-0422.dataSourceInvalid", "Перевірка потребує відомого транспорту й адреси до 400 символів.", code);
        }

        await ValidateAddressAsync(code, transport, address, spare, catalog, ct).ConfigureAwait(false);

        return (address, spare);
    }

    private sealed record Parsed(LocalizedText Name, string Endpoint, string? SecondaryEndpoint, int MaxParallel);

    private async Task<Parsed> ValidateAsync(
        string code,
        IReadOnlyDictionary<string, string>? name,
        ExternalTransport transport,
        string? endpoint,
        string? secondaryEndpoint,
        string? catalog,
        int? maxParallel,
        int? exceptId,
        CancellationToken ct)
    {
        var address = Trim(endpoint);
        var spare = Trim(secondaryEndpoint);
        var parallel = maxParallel ?? 4;

        var named = name?.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Trim(), StringComparer.OrdinalIgnoreCase);

        if (named is not { Count: > 0 }
            || !Enum.IsDefined(transport)
            || address is not { Length: > 0 and <= 400 }
            || spare is { Length: > 400 }
            || parallel is < 1 or > MaxParallelCeiling)
        {
            throw ListDataSourcesHandler.Invalid(
                "err.ECR-REQ-0422.dataSourceInvalid",
                "Джерело потребує назви хоча б однією мовою, відомого транспорту, адреси до 400 символів "
                + $"і стелі паралельних звернень 1..{MaxParallelCeiling}.",
                code);
        }

        // ⛔ Облікові дані в адресі ловляться ДО перевірки унікальності коду:
        // інакше перший же дублікат ховав би причину, через яку відмовляти
        // треба в будь-якому разі.
        await ValidateAddressAsync(code, transport, address, spare, catalog, ct).ConfigureAwait(false);

        if (await store.IsCodeTakenAsync(code, exceptId, ct).ConfigureAwait(false))
        {
            throw ListDataSourcesHandler.Invalid(
                "err.ECR-REQ-0422.dataSourceCodeTaken", $"Джерело з кодом «{code}» уже є.", code);
        }

        return new Parsed(new LocalizedText(named), address, spare, parallel);
    }

    /// <summary>Адресна частина валідації: облікові дані в рядку, поле транспорту, політика адреси.</summary>
    private async Task ValidateAddressAsync(
        string code, ExternalTransport transport, string address, string? spare, string? catalog, CancellationToken ct)
    {
        RequireNoCredentials(transport, address, "endpoint");
        RequireNoCredentials(transport, spare, "secondaryEndpoint");

        RequireReadByTransport(transport, spare, Trim(catalog), code);

        if (transport == ExternalTransport.PiWebApi)
        {
            var bound = secrets.Find(SecretNamePrefix + code);
            var negotiate = string.IsNullOrWhiteSpace(bound)
                            || string.Equals(bound.Trim(), "Negotiate", StringComparison.OrdinalIgnoreCase);

            await RequireAllowedEndpointAsync(address, "endpoint", negotiate, ct).ConfigureAwait(false);

            if (negotiate && logger is not null && network?.AllowedHosts is not { Count: > 0 })
            {
                LogNegotiateWithoutAllowlist(logger, code);
            }

            if (spare is { Length: > 0 })
            {
                await RequireAllowedEndpointAsync(spare, "secondaryEndpoint", negotiate, ct).ConfigureAwait(false);
            }
        }

        if (transport is ExternalTransport.PiSqlClient or ExternalTransport.Sql)
        {
            // L3-05 (D-279): Sql — рядок з'єднання SqlClient, та сама політика адреси, що й PiSqlClient (D-245).
            var sqlClient = transport == ExternalTransport.Sql;

            await RequireSqlServerAddressAsync(address, "endpoint", code, sqlClient, ct).ConfigureAwait(false);

            if (spare is { Length: > 0 })
            {
                await RequireSqlServerAddressAsync(spare, "secondaryEndpoint", code, sqlClient, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Адреса PiSqlClient (ODBC) чи Sql (SqlClient) — ім'я сервера, не URL; link-local/metadata (літерал
    /// чи розв'язаний) відхиляється; для Sql — ще й заборонені параметри (<c>AttachDBFilename</c> тощо).
    /// Збій розв'язання не блокує (внутрішні імена). Хост поза <c>PiWebApi:AllowedHosts</c> — лише Warning.
    /// </summary>
    private async Task RequireSqlServerAddressAsync(
        string address, string field, string code, bool sqlClient, CancellationToken ct)
    {
        var verdict = sqlClient
            ? DataSourceEndpointPolicy.CheckSqlClientConnectionString(address)
            : DataSourceEndpointPolicy.CheckSqlServerAddress(address);

        // ⛔ ent4 P2-1: кожен сервер рядка з'єднання, а не весь рядок як «ім'я».
        var hosts = verdict != EndpointVerdict.Allowed
            ? []
            : (sqlClient
                ? DataSourceEndpointPolicy.SqlClientHostsOf(address)
                : DataSourceEndpointPolicy.SqlHostsOf(address)) ?? [];

        foreach (var host in hosts)
        {
            if (verdict != EndpointVerdict.Allowed || network is null || IPAddress.TryParse(host, out _))
            {
                continue;
            }

            var resolved = await network.ResolveAsync(host, ct).ConfigureAwait(false);

            if (DataSourceEndpointPolicy.IsResolvedNameForbidden(resolved, DataSourceEndpointPolicy.IsLinkLocal))
            {
                verdict = EndpointVerdict.HostForbidden;
            }
        }

        if (verdict == EndpointVerdict.Allowed)
        {
            // ⛔ Голе ім'я сервера (`server`, `host:port`) політика адреси пропускає — вона про хости, і нею ж
            // перевіряється SMTP-хост. Але адаптери розбирають Endpoint як РЯДОК З'ЄДНАННЯ
            // (`SqlConnectionStringBuilder`, `OdbcConnectionStringBuilder`), і голе ім'я падало лише під час
            // збору (`connectionStringBroken`). Тому джерело без жодної пари `ключ=значення` не зберігається.
            if (!address.Contains('=', StringComparison.Ordinal))
            {
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid,
                    "Адреса джерела Sql / PiSqlClient має бути рядком з'єднання (ключ=значення через «;»), а не голим ім'ям сервера.",
                    new Dictionary<string, object?> { ["messageKey"] = NotConnectionStringKey, ["field"] = field });
            }

            // ⛔ SRC-1: ODBC запускає будь-який встановлений драйвер з `Driver=` — PiSqlClient дозволено лише драйвер
            // PI SQL Client (і явний перелік конфігурації), інакше `Driver={SQL Server};…;Trusted_Connection=Yes` читав би
            // базу ECR службовим обліковим записом. Той самий перелік адаптер перевіряє перед кожним з'єднанням.
            if (!sqlClient)
            {
                verdict = DataSourceEndpointPolicy.CheckPiSqlClientConnectionString(
                    address, network?.PiSqlClientAllowedDrivers, network?.PiSqlClientAllowedDsns);
            }

            if (verdict == EndpointVerdict.Allowed)
            {
                if (logger is not null && network?.AllowedHosts is { Count: > 0 } allowed
                    && hosts.Any(host => !DataSourceEndpointPolicy.IsHostAllowed(host, allowed)))
                {
                    LogSqlHostOutsideAllowlist(logger, code);
                }

                return;
            }
        }

        var key = verdict switch
        {
            EndpointVerdict.Scheme => "err.ECR-REQ-0422.dataSourceEndpointSqlScheme",
            EndpointVerdict.HostForbidden => "err.ECR-REQ-0422.dataSourceEndpointSqlLinkLocal",
            EndpointVerdict.ForbiddenOption => "err.ECR-REQ-0422.dataSourceEndpointSqlForbiddenOption",
            EndpointVerdict.DriverNotAllowed => DriverNotAllowedKey,
            _ => "err.ECR-REQ-0422.dataSourceEndpointMalformed",
        };

        throw new BusinessRuleException(
            ErrorCodes.RequestInvalid,
            $"Адресу джерела відхилено політикою ({verdict}).",
            new Dictionary<string, object?> { ["messageKey"] = key, ["field"] = field });
    }

    /// <summary>Адреса PI Web API проходить політику SSRF (<see cref="DataSourceEndpointPolicy"/>).</summary>
    private async Task RequireAllowedEndpointAsync(string address, string field, bool negotiate, CancellationToken ct)
    {
        var verdict = DataSourceEndpointPolicy.CheckAddress(address, negotiate, network?.AllowedHosts);

        if (verdict == EndpointVerdict.Allowed && network is not null
            && DataSourceEndpointPolicy.HostNeedingResolution(address) is { } name)
        {
            // Кожна A/AAAA-адреса; приватні за ім'ям дозволені (корпоративний AF).
            var resolved = await network.ResolveAsync(name, ct).ConfigureAwait(false);

            if (DataSourceEndpointPolicy.IsResolvedNameForbidden(resolved, DataSourceEndpointPolicy.IsBlocked))
            {
                verdict = EndpointVerdict.HostForbidden;
            }
        }

        // ⛔ PT-5 (пентест 2026-11): секрет у заголовку (Basic/Bearer) не йде відкритим текстом. Для Negotiate схема
        // не обмежується: квиток Kerberos не є повторно вживаним секретом. `http://` — лише за явним
        // `PiWebApi:AllowInsecureHttp = true`; без порту мережі (тестові фабрики) — заборонено, як і за замовчуванням.
        if (verdict == EndpointVerdict.Allowed && !negotiate && network is not { AllowInsecureHttp: true }
            && address.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            verdict = EndpointVerdict.Scheme;
        }

        var key = verdict switch
        {
            EndpointVerdict.Allowed => null,
            EndpointVerdict.Scheme => "err.ECR-REQ-0422.dataSourceEndpointScheme",
            EndpointVerdict.HostForbidden => "err.ECR-REQ-0422.dataSourceEndpointHostForbidden",
            EndpointVerdict.HostNotAllowed => "err.ECR-REQ-0422.dataSourceEndpointHostNotAllowed",
            _ => "err.ECR-REQ-0422.dataSourceEndpointMalformed",
        };

        if (key is not null)
        {
            // ⚠ Відмова називає ПОЛЕ, а не вміст адреси.
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Адресу джерела відхилено політикою ({verdict}).",
                new Dictionary<string, object?> { ["messageKey"] = key, ["field"] = field });
        }
    }

    /// <summary>
    /// Слова, поява яких в адресі означає, що в неї вписали обліковий секрет.
    /// </summary>
    /// <remarks>
    /// ⚠ Саме ці, бо саме так їх пишуть: <c>Password=</c>/<c>Pwd=</c> — рядок
    /// з'єднання SQL Server, <c>sig=</c> — підпис URL Azure, решта — ключі API
    /// параметром запиту.
    /// </remarks>
    private static readonly string[] CredentialMarkers =
    [
        "password=", "pwd=", "secret=", "token=", "apikey=", "api-key=", "accesskey=", "sig=",
    ];

    /// <summary>
    /// Адреса не має нести облікових даних.
    /// </summary>
    /// <remarks>
    /// ⛔ Це і є «write-only» у тому вигляді, який лишився після <c>Q15-06</c>.
    /// Сховища секретів немає, отже єдиний спосіб покласти пароль у базу —
    /// вписати його в НЕСЕКРЕТНЕ поле; для транспорту <c>Sql</c> адреса і є
    /// рядком з'єднання, тож <c>Server=…;Password=…</c> тут виглядає природно.
    /// Пароль пішов би в <c>ext.DataSource</c>, у резервну копію — і назад у
    /// КОЖНУ відповідь <c>GET</c>.
    ///
    /// ⚠ Відмова не повторює введеного: інакше пароль, який ми щойно
    /// відмовилися зберігати, поїхав би в журнал разом із її текстом. Тому
    /// відмова називає ПОЛЕ (<c>field</c>: <c>endpoint</c> або
    /// <c>secondaryEndpoint</c>), а не вміст. Несуть обидві — називається
    /// <c>endpoint</c>: перевірка йде в порядку полів форми і зупиняється на першому.
    /// </remarks>
    internal static void RequireNoCredentials(ExternalTransport transport, string? address, string field)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        // ⛔ R-04, перша лінія: рядок з'єднання розбирається правилами драйвера, і відмова — за ІМЕНЕМ ключа (`uid`,
        // `user id`, `userid`, `pwd`, …). Підрядок не бачив `userid=` і ламався на табуляції перед `=`. Рядок, що не
        // розбирається, відхиляється без повтору вмісту.
        if (SourceConnectionString.IsConnectionString(transport) && address.Contains('=', StringComparison.Ordinal))
        {
            var builder = SourceConnectionString.Parse(transport, address)
                          ?? throw new BusinessRuleException(
                              ErrorCodes.RequestInvalid,
                              "Рядок з'єднання джерела не розбирається.",
                              new Dictionary<string, object?>
                              {
                                  ["messageKey"] = "err.ECR-REQ-0422.dataSourceEndpointMalformed",
                                  ["field"] = field,
                              });

            if (SourceConnectionString.HasCredentialKey(builder))
            {
                throw CarriesSecret(field);
            }
        }

        // Друга лінія — підрядок: прибираються ВСІ пробільні символи (`Password = x`, табуляція, перенос рядка).
        var packed = string.Concat(address.Where(c => !char.IsWhiteSpace(c)));

        if (CredentialMarkers.Any(marker => packed.Contains(marker, StringComparison.OrdinalIgnoreCase))
            || HasUserInfo(address))
        {
            throw CarriesSecret(field);
        }
    }

    private static BusinessRuleException CarriesSecret(string field)
        => new(
            ErrorCodes.RequestInvalid,
            "Адреса джерела не має нести облікових даних: логін і пароль задаються полями автентифікації.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REQ-0422.dataSourceEndpointCarriesSecret",
                ["field"] = field,
            });

    /// <summary>Шифрує новий пароль плану ДО транзакції: повтор стратегії не шифрує вдруге.</summary>
    private byte[]? ProtectPassword(SourceCredentialPlan plan)
    {
        if (plan.NewPassword is not { } password)
        {
            return null;
        }

        var resolver = credentials
                       ?? throw new InvalidOperationException("IDataSourceCredentialResolver не зареєстровано.");

        return resolver.Protect(password);
    }

    /// <summary>
    /// Подія безпеки <see cref="CredentialEventType"/> (R-14): режим, логін і ФАКТ зміни пароля — без значення й довжини.
    /// </summary>
    private Task AuditCredentialsAsync(
        int byUserId, DataSource source, SourceCredentialPlan plan, bool hadPassword, CancellationToken ct)
    {
        if (!plan.Changed)
        {
            return Task.CompletedTask;
        }

        var details = new
        {
            id = source.Id,
            code = source.Code,
            authMode = source.AuthMode.ToString(),
            userName = source.UserName,
            passwordChanged = plan.NewPassword is not null,
            passwordCleared = plan.NewPassword is null && hadPassword && !source.HasPassword,
        };

        return audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow, CredentialEventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(details), byUserId, currentUser.CorrelationId),
            ct);
    }

    /// <summary>Чи адреса має частину <c>scheme://user:pass@host</c>.</summary>
    private static bool HasUserInfo(string address)
    {
        var scheme = address.IndexOf("://", StringComparison.Ordinal);

        if (scheme < 0)
        {
            return false;
        }

        var rest = address[(scheme + 3)..];
        var at = rest.IndexOf('@', StringComparison.Ordinal);
        var slash = rest.IndexOf('/', StringComparison.Ordinal);

        return at > 0 && (slash < 0 || at < slash) && rest[..at].Contains(':', StringComparison.Ordinal);
    }

    /// <summary>
    /// Прив'язати секрет середовища до (нової) адреси може лише той, хто цей
    /// секрет знає.
    /// </summary>
    /// <remarks>
    /// ⛔ Рішення (S3): <b>повторне введення в тому ж запиті</b>, а не
    /// «скидання» прив'язки. Скинути нічого: секрет живе в конфігурації
    /// процесу, а не в базі (<c>Q15-06</c>), <c>SecretName</c> — обов'язкова
    /// колонка, і відв'язка потребувала б міграції та окремої дії «прив'язати
    /// знову», якої в API немає. Повторне введення — це доказ знання: хто має
    /// лише <c>Integration.Manage</c>, не має секрету, тож і перенаправити його
    /// не може; хто секрет знає — переносить джерело одним запитом.
    ///
    /// ⚠ Секрету в середовищі немає (типовий стан, Windows-автентифікація) —
    /// перевірки немає: переносити нічого.
    ///
    /// ⚠ Одна відмова на «не ввели» і «ввели не те» — без оракула, який
    /// дозволив би підбирати значення, дивлячись на різницю відповідей.
    /// Порівняння — за сталий час. Значення не потрапляє ні в текст відмови,
    /// ні в журнал.
    /// </remarks>
    private void RequireSecretConfirmation(string secretName, string? confirmation, string code)
    {
        if (secrets.Find(secretName) is not { Length: > 0 } bound)
        {
            return;
        }

        var matches = confirmation is { Length: > 0 }
                      && CryptographicOperations.FixedTimeEquals(
                          Encoding.UTF8.GetBytes(confirmation), Encoding.UTF8.GetBytes(bound));

        if (!matches)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Адреса джерела «{code}» нова, тож його секрет треба ввести повторно: "
                + "секрет середовища йде лише на адресу, яку підтвердив той, хто його знає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SecretReentryRequiredKey,
                    ["field"] = "secretConfirmation",
                    ["code"] = code,
                });
        }
    }

    private bool IsNegotiate(string secretName)
    {
        var bound = secrets.Find(secretName);

        return string.IsNullOrWhiteSpace(bound)
               || string.Equals(bound.Trim(), "Negotiate", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Trim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task AuditAsync(int byUserId, object details, CancellationToken ct)
        => audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow, EventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(details), byUserId, currentUser.CorrelationId),
            ct);
}

/// <summary>
/// Що вважається «тією самою адресою» джерела — межа, за якою секрет треба
/// підтвердити повторно (S3).
/// </summary>
/// <remarks>
/// ⛔ Правило консервативне: сумнів — це зміна. Зайве повторне введення
/// коштує адміністраторові хвилину, пропущена зміна — службового секрету.
/// <list type="bullet">
/// <item>Інший транспорт — зміна: та сама стрічка читається іншим адаптером
/// і означає іншу ціль.</item>
/// <item>URL (<c>http</c>/<c>https</c>, транспорт PI Web API): порівнюються
/// схема, хост, порт, шлях і рядок запиту. Не зміна — лише регістр схеми й
/// хоста, явний типовий порт (<c>:443</c>) і кінцева <c>/</c>. Шлях — зміна:
/// на тому самому хості за іншим шляхом може стояти інший застосунок
/// (зворотний проксі). Фрагмент (<c>#…</c>) не йде в мережу й ігнорується.</item>
/// <item>Рядок з'єднання (<c>Sql</c>, <c>PiSqlClient</c>): порівнюються ВСІ
/// пари «ключ=значення»; не зміна — лише порядок ключів, пробіли й регістр
/// назв ключів. Білого списку «безпечних» ключів немає навмисно: секрет
/// перенаправляють не лише <c>Server</c>, а й <c>Failover Partner</c>,
/// <c>Network Library</c>, а <c>Encrypt</c>/<c>TrustServerCertificate</c>
/// роблять його видимим у мережі.</item>
/// <item>Запасна адреса — за тими самими правилами: адаптер, що колись почне
/// нею користуватися, понесе туди той самий секрет.</item>
/// </list>
/// Каталог (<c>Catalog</c>) не адреса: він обирає базу на ТОМУ САМОМУ сервері.
/// </remarks>
public static class DataSourceAddress
{
    /// <summary>Чи дві конфігурації ведуть секрет в одне й те саме місце.</summary>
    public static bool SameTarget(
        ExternalTransport oldTransport, string? oldEndpoint, string? oldSecondary,
        ExternalTransport newTransport, string? newEndpoint, string? newSecondary)
        => oldTransport == newTransport
           && string.Equals(Canonical(newTransport, oldEndpoint), Canonical(newTransport, newEndpoint), StringComparison.Ordinal)
           && string.Equals(Canonical(newTransport, oldSecondary), Canonical(newTransport, newSecondary), StringComparison.Ordinal);

    /// <summary>Канонічна форма адреси; <c>null</c> — адреси немає.</summary>
    /// <remarks>
    /// ✎ R-10: рядок з'єднання розбирається правилами ТРАНСПОРТУ (ODBC для PiSqlClient, SqlClient для Sql) — тими,
    /// якими його читатиме драйвер. Загальний розбір бачив <c>AF Server={x;Server=evil}</c> і переставлену пару як
    /// «те саме», а ODBC — ні.
    /// </remarks>
    public static string? Canonical(ExternalTransport transport, string? address)
    {
        if (SourceConnectionString.IsConnectionString(transport) && !string.IsNullOrWhiteSpace(address))
        {
            return SourceConnectionString.Canonical(transport, address.Trim()) ?? address.Trim();
        }

        return Canonical(address);
    }

    /// <summary>Канонічна форма адреси без знання транспорту (URL або рядок за загальними правилами).</summary>
    public static string? Canonical(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var text = address.Trim();

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{uri.Scheme}://{uri.IdnHost.ToUpperInvariant()}:{uri.Port}{uri.AbsolutePath.TrimEnd('/')}{uri.Query}");
        }

        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = text };

            if (builder.Count > 0)
            {
                return string.Join(
                    ";",
                    builder.Keys.Cast<string>()
                        .Select(key => (Key: key.ToUpperInvariant(), Value: Convert.ToString(builder[key], CultureInfo.InvariantCulture)))
                        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => $"{pair.Key}={pair.Value}"));
            }
        }
        catch (ArgumentException)
        {
            // Не розбирається як рядок з'єднання — порівнюється як є.
        }

        return text;
    }
}

/// <summary>
/// Видалення джерела. Право <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ <b>Заборона, а не каскад.</b> Каскад потягнув би сутності збору, їхні
/// мапінги, розклади і ВСІ зібрані точки <c>ext.RawDataPoint</c> разом із
/// журналом покриття: одна кнопка стирала б історію вимірювань, за якою вже
/// пораховані й підписані документи. Джерело, з якого більше не збирають,
/// вимикається (<c>isActive = false</c>) — це оборотно; видаляється лише те,
/// на що ніщо не спирається.
/// </remarks>
public sealed class DeleteDataSourceHandler(
    IDataSourceStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>
    /// Код відмови: на джерело ще спирається конфігурація збору.
    /// </summary>
    /// <remarks>
    /// ⚠ Значення те саме, що в <see cref="RestartJobHandler.NotFailedErrorCode"/>,
    /// НАВМИСНО: одна природа відмови («стан не дозволяє дію»), один
    /// HTTP-статус, і арм у <c>ExceptionHandlingMiddleware</c> мапить саме код.
    /// </remarks>
    public const string InUseErrorCode = ErrorCodes.JobStateConflict;

    /// <summary>Тип події в журналі безпеки.</summary>
    public const string EventType = "DataSourceDeleted";

    /// <summary>Прибирає джерело, на яке ніщо не спирається.</summary>
    public async Task HandleAsync(int id, string? ifMatch, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct).ConfigureAwait(false);

        var source = await ListDataSourcesHandler.FindAsync(store, id, ct).ConfigureAwait(false);
        ListDataSourcesHandler.RequireCurrentVersion(source, ifMatch);

        var usage = await store.CountUsageAsync(id, ct).ConfigureAwait(false);

        if (usage.SourceEntities > 0 || usage.CollectionSchedules > 0)
        {
            throw new BusinessRuleException(
                InUseErrorCode,
                $"На джерело «{source.Code}» спирається {usage.SourceEntities} сутностей збору "
                + $"і {usage.CollectionSchedules} розкладів: вимкніть його замість видалення.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0409.dataSourceInUse",
                    ["sourceEntities"] = usage.SourceEntities.ToString(CultureInfo.InvariantCulture),
                    ["collectionSchedules"] = usage.CollectionSchedules.ToString(CultureInfo.InvariantCulture),
                });
        }

        store.Remove(source);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow, EventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(new { id, code = source.Code }), profile.UserId,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Які джерела зараз опитують перевіркою з'єднання.
/// </summary>
/// <remarks>
/// ⛔ Синглтон процесу, і цього досить: планувальник теж у пам'яті процесу
/// (<c>D-66</c>). Розподілений замок коштував би таблиці й прибирання
/// застряглих записів заради дії, яка триває секунди.
/// </remarks>
public sealed class SourceProbeGate
{
    private readonly ConcurrentDictionary<int, byte> inFlight = new();

    private readonly ConcurrentDictionary<string, byte> inFlightTargets = new(StringComparer.Ordinal);

    /// <summary>Займає джерело; <c>false</c> — проба вже йде.</summary>
    public bool TryBegin(int dataSourceId) => inFlight.TryAdd(dataSourceId, 0);

    /// <summary>Звільняє джерело.</summary>
    public void End(int dataSourceId) => inFlight.TryRemove(dataSourceId, out _);

    /// <summary>Займає ціль перевірки з форми (користувач + відбиток цілі, §13.1 e); <c>false</c> — уже йде.</summary>
    public bool TryBegin(string targetKey) => inFlightTargets.TryAdd(targetKey, 0);

    /// <summary>Звільняє ціль.</summary>
    public void End(string targetKey) => inFlightTargets.TryRemove(targetKey, out _);

    private readonly ConcurrentDictionary<string, ProbeLease> probesInFlight = new(StringComparer.Ordinal);

    /// <summary>
    /// Займає слот проби до її СПРАВЖНЬОГО завершення (а не до дедлайну); <c>null</c> — попередня проба цього джерела
    /// чи цілі ще висить у драйвері і молодша за <paramref name="maxOrphanAge"/>.
    /// </summary>
    /// <param name="probeKey">Ключ цілі (<see cref="TestDataSourceFormHandler.ProbeKey"/>).</param>
    /// <param name="time">Годинник віку слота.</param>
    /// <param name="maxOrphanAge">Скільки найдовше сирота тримає слот.</param>
    /// <param name="reclaimedAge">Вік відібраного застарілого слота; <c>null</c> — слот був вільний.</param>
    /// <returns>Оренда слота — її передають у <see cref="EndProbe"/>; <c>null</c> — слот зайнятий.</returns>
    /// <remarks>
    /// ⛔ fx-source-test-orphans AC-1: не більше однієї проби на ціль. Сирота за дедлайном тримає слот, доки драйвер не
    /// поверне керування, — повторна перевірка не відкриває ще одне ODBC-з'єднання і (з UserPassword) ще одну спробу
    /// входу, а одразу отримує тайм-аут.
    /// <para>
    /// ✎ L-рев'ю #1092: драйвер, що не повертається ніколи, тримав би слот до перезапуску служби — перевірка цілі
    /// назавжди «тайм-аут». Тому слот, старший за <paramref name="maxOrphanAge"/>, відбирається; оренда сироти після
    /// цього нічого не звільняє (<see cref="EndProbe"/> знімає лише СВОЮ оренду), тож нова проба слота не втрачає.
    /// </para>
    /// </remarks>
    public ProbeLease? TryBeginProbe(
        string probeKey, TimeProvider time, TimeSpan maxOrphanAge, out TimeSpan? reclaimedAge)
    {
        ArgumentNullException.ThrowIfNull(time);

        reclaimedAge = null;
        var lease = new ProbeLease(time.GetUtcNow());

        while (true)
        {
            if (probesInFlight.TryAdd(probeKey, lease))
            {
                return lease;
            }

            if (!probesInFlight.TryGetValue(probeKey, out var held))
            {
                continue;
            }

            var age = lease.StartedAt - held.StartedAt;
            if (age < maxOrphanAge)
            {
                return null;
            }

            if (probesInFlight.TryUpdate(probeKey, lease, held))
            {
                reclaimedAge = age;
                return lease;
            }
        }
    }

    /// <summary>Звільняє слот проби — лише якщо він досі тримається цією орендою.</summary>
    /// <param name="probeKey">Ключ цілі.</param>
    /// <param name="lease">Оренда з <see cref="TryBeginProbe"/>.</param>
    public void EndProbe(string probeKey, ProbeLease lease)
        => probesInFlight.TryRemove(KeyValuePair.Create(probeKey, lease));
}

/// <summary>
/// Оренда слота проби (<see cref="SourceProbeGate.TryBeginProbe"/>). ⛔ Клас, а не record: оренди порівнюються за
/// посиланням — дві оренди з однаковим часом не мусять звільняти одна одну.
/// </summary>
public sealed class ProbeLease
{
    /// <summary>Створює оренду.</summary>
    /// <param name="startedAt">Коли слот зайнято.</param>
    public ProbeLease(DateTimeOffset startedAt) => StartedAt = startedAt;

    /// <summary>Коли слот зайнято.</summary>
    public DateTimeOffset StartedAt { get; }
}

/// <summary>
/// Перевірка з'єднання з джерелом. Право <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⚠ Проба йде ТИМ САМИМ адаптером, яким потім збиратимуть
/// (<see cref="IExternalDataSource.DiscoverAsync"/>). Окремий «ping» ходив би
/// іншою дорогою й зеленів би саме тоді, коли збір не працює: доступ до кореня
/// Web API і доступ до бази AF — різні права службового запису.
///
/// ✎ 2026-12-09 (source-test-hang, рішення замовника): причина більше не вводиться — у журналі безпеки лишаються
/// хто, коли, яке джерело, <c>ok</c> і <c>timedOut</c>. Перевірка обмежена дедлайном <see cref="SourceTestPolicy"/>.
/// </remarks>
public sealed partial class TestDataSourceConnectionHandler(
    IDataSourceStore store,
    IEnumerable<IExternalDataSource> adapters,
    SourceProbeGate gate,
    IAccessDecisionService access,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<TestDataSourceConnectionHandler> logger,
    SourceTestPolicy? policy = null)
{
    private readonly SourceTestPolicy deadline = policy ?? SourceTestPolicy.Default;

    /// <summary>Відмовило в автентифікації (<c>401</c>/<c>403</c>, «Login failed»).</summary>
    public const string FailureAuth = "auth";

    /// <summary>TCP-з'єднання не встановилося, ім'я не резолвиться, джерело відповіло помилкою.</summary>
    public const string FailureUnreachable = "unreachable";

    /// <summary>TLS-рукостискання не вдалося (сертифікат, протокол).</summary>
    public const string FailureTls = "tls";

    /// <summary>Джерело не відповіло вчасно.</summary>
    public const string FailureTimeout = "timeout";

    /// <summary>Будь-що інше.</summary>
    public const string FailureOther = "other";

    /// <summary>Транспорт джерела не має адаптера.</summary>
    public const string FailureAdapterNotRegistered = "adapterNotRegistered";

    /// <summary>
    /// Джерело не налаштоване до кінця (немає запиту, рядок з'єднання не читається, адресу відхиляє політика): до
    /// джерела ніхто не ходив, лагодити треба налаштування (b14 source-test-flert, AC-3).
    /// </summary>
    public const string FailureNotConfigured = "notConfigured";

    /// <summary>З'єднання відкрилося, а налаштований запит упав на боці джерела (AC-3).</summary>
    public const string FailureQuery = "query";

    /// <summary>Збережений пароль не читається — ввести заново (R-03).</summary>
    public const string FailureCredentialsUnreadable = "credentialsUnreadable";

    /// <summary>Джерело вже відхилило збережений пароль; до заміни пароля з'єднання не відкривається (R-03).</summary>
    public const string FailureCredentialsRejected = "credentialsRejected";

    /// <summary>Усі категорії відмови, які може віддати проба.</summary>
    public static readonly IReadOnlyList<string> FailureCategories =
    [
        FailureAuth, FailureUnreachable, FailureTls, FailureTimeout, FailureOther, FailureAdapterNotRegistered,
        FailureNotConfigured, FailureQuery, FailureCredentialsUnreadable, FailureCredentialsRejected,
    ];

    /// <summary>Відповідь «відмова» з категорією.</summary>
    internal static DataSourceTestResult Failed(string category)
        => new(false, category, 0, "integration.test.failed." + category);

    /// <summary>
    /// Ключ успіху без каталогу: з'єднання ціле, а запиту каталогу сутностей немає (AC-2). Не відмова — джерело
    /// на кшталт FLERT (склад газу) каталогу не має за задумом.
    /// </summary>
    public const string ConnectedNoCatalogKey = "integration.test.connectedNoCatalog";

    /// <summary>Код відмови: перевірка цього джерела вже виконується.</summary>
    public const string AlreadyRunningErrorCode = ErrorCodes.JobStateConflict;

    /// <summary>Тип події в журналі безпеки.</summary>
    public const string EventType = "DataSourceConnectionTested";

    /// <summary>Ключ відмови за дедлайном перевірки (<c>{seconds}</c> — <see cref="DataSourceTestResult.TimeoutSeconds"/>).</summary>
    public const string TimeoutKey = "integration.test.timeout";

    /// <summary>Опитує джерело; відмова джерела — відповідь, а не виняток.</summary>
    /// <remarks>✎ source-test-hang: причини немає; старий клієнт, що її шле, не ламається — поле ігнорується.</remarks>
    public async Task<DataSourceTestResult> HandleAsync(int id, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct).ConfigureAwait(false);

        var source = await ListDataSourcesHandler.FindAsync(store, id, ct).ConfigureAwait(false);

        // ⛔ Ворота ПЕРЕД пробою. Без них кожен зайвий натиск кнопки відкриває
        // ще одне з'єднання до чужої системи, а відповіді приходять у довільному
        // порядку: екран показує результат тієї проби, яка повернулася останньою,
        // а не останньої запущеної.
        if (!gate.TryBegin(id))
        {
            throw new BusinessRuleException(
                AlreadyRunningErrorCode,
                $"Перевірка з'єднання з джерелом «{source.Code}» уже виконується.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0409.dataSourceTestRunning",
                    ["code"] = source.Code,
                });
        }

        DataSourceTestResult result;
        bool timedOut;

        try
        {
            // ⛔ R-03: джерело вже відхилило збережений пароль — до драйвера не йдемо (AC-6b).
            // ⛔ source-test-hang: замок знімається за ДЕДЛАЙНОМ, а не за драйвером — інакше повисле ODBC-з'єднання
            // тримало б 409 на всі повторні перевірки цього джерела хвилинами.
            (result, timedOut) = source is { AuthMode: SourceAuthMode.UserPassword, CredentialsRejectedAt: not null }
                ? (Failed(FailureCredentialsRejected), false)
                : await WithDeadlineAsync(
                        deadline, token => ProbeAsync(source, token), logger, source.Code, gate, ProbeKey(source), ct)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // ⛔ fx-source-test-orphans AC-2: клієнт перервав запит — перевірка однаково лишає слід у журналі безпеки.
            await WriteCancelledAsync(
                    audit, clock, profile.UserId, currentUser.CorrelationId,
                    new { id, code = source.Code, ok = false, timedOut = false, cancelled = true })
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            gate.End(id);
        }

        // ⛔ У деталях — факт і підсумок, без тексту відмови транспорту: його
        // складає не наш код, і адреса джерела поїхала б у журнал разом із ним.
        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow, EventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(new { id, code = source.Code, ok = result.Ok, timedOut }),
                profile.UserId, currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        return result;
    }

    /// <summary>Відмова «джерело не відповіло за N с» (дедлайн перевірки, не тайм-аут драйвера).</summary>
    internal static DataSourceTestResult TimedOut(SourceTestPolicy policy)
        => new(false, FailureTimeout, 0, TimeoutKey, policy.TimeoutSeconds);

    /// <summary>
    /// Проба під загальним дедлайном: повертає керування за <see cref="SourceTestPolicy.Timeout"/>, навіть якщо адаптер
    /// ігнорує токен і висить (source-test-hang). <c>TimedOut</c> — <c>true</c>, коли спрацював саме дедлайн.
    /// </summary>
    /// <remarks>
    /// ⚠ Повисла задача адаптера («сирота») не кидається напризволяще: її завершення дочікується у фоні й пишеться в
    /// серверний журнал зі скільки вона висіла; її з'єднання ODBC адаптер закриває, а не повертає в оренду
    /// (токен уже скасовано, <c>ConnectionSlot</c>).
    /// </remarks>
    internal static async Task<(DataSourceTestResult Result, bool TimedOut)> WithDeadlineAsync(
        SourceTestPolicy policy,
        Func<CancellationToken, Task<DataSourceTestResult>> probe,
        ILogger logger,
        string dataSource,
        SourceProbeGate gate,
        string probeKey,
        CancellationToken ct)
    {
        // ⛔ fx-source-test-orphans AC-1: попередня проба ще висить у драйвері — нову не стартуємо, а одразу тайм-аут.
        // ✎ L-рев'ю #1092: сирота, старша за MaxOrphanAge, слот уже не тримає.
        var lease = gate.TryBeginProbe(probeKey, policy.Time, MaxOrphanAge(policy), out var reclaimed);
        if (lease is null)
        {
            LogProbeStillOrphaned(logger, dataSource, policy.TimeoutSeconds);
            return (TimedOut(policy), true);
        }

        if (reclaimed is { } staleAge)
        {
            LogStaleProbeReclaimed(logger, dataSource, staleAge);
        }

        var orphaned = false;
        try
        {
            using var deadline = policy.StartDeadline();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var started = policy.Time.GetTimestamp();

            // ⛔ Пробу — на пул потоків, а не на потоці виклику: OdbcConnection не має справжнього OpenAsync
            // (DbConnection.OpenAsync виконує блокуючий Open()), тож драйвер, що повис ДО першого await, інакше тримав би
            // цей потік і WaitAsync нижче не досягався б (рев'ю #1084). Токен знято до Task.Run: `linked` може бути
            // звільнено, поки сирота ще не стартувала; сам Task.Run не скасовується, щоб проба не зникла без журналу.
            var token = linked.Token;
            var running = Task.Run(() => probe(token), CancellationToken.None);

            try
            {
                return (await running.WaitAsync(linked.Token).ConfigureAwait(false), false);
            }
            catch (OperationCanceledException) when (!running.IsCompleted || deadline.IsCancellationRequested)
            {
                // Слот проби тепер звільняє сирота — коли драйвер справді поверне керування.
                orphaned = true;
                Abandon(running, policy.Time, started, logger, dataSource, () => gate.EndProbe(probeKey, lease));

                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                LogProbeTimedOut(logger, dataSource, policy.TimeoutSeconds);

                return (TimedOut(policy), true);
            }
        }
        finally
        {
            if (!orphaned)
            {
                gate.EndProbe(probeKey, lease);
            }
        }
    }

    /// <summary>Скільки дедлайнів найдовше сирота тримає слот проби (L-рев'ю #1092).</summary>
    internal const int OrphanAgeDeadlines = 2;

    /// <summary>Вік сироти, після якого слот проби відбирається: <see cref="OrphanAgeDeadlines"/> дедлайни.</summary>
    internal static TimeSpan MaxOrphanAge(SourceTestPolicy policy) => policy.Timeout * OrphanAgeDeadlines;

    /// <summary>
    /// Ключ слота проби збереженого джерела — ТОЙ САМИЙ, що й з форми для тієї ж цілі (L-рев'ю #1092): відбиток хостів
    /// і облікового запису (<see cref="TestDataSourceFormHandler.Fingerprint"/>). Два з'єднання до однієї цілі, чи
    /// збережене джерело і форма, не пробують її одночасно.
    /// </summary>
    /// <param name="source">Збережене джерело.</param>
    /// <remarks>
    /// ⚠ Лише для транспортів, які перевіряє й форма (PiSqlClient, Sql — <see cref="DataSource.SupportsUserPassword"/>):
    /// відбиток розбирає рядок з'єднання ODBC/SqlClient, а URL PI Web API він звів би до схеми (<c>https</c>), і всі
    /// джерела Web API ділили б один слот. Для решти — ключ за ідентифікатором джерела.
    /// </remarks>
    internal static string ProbeKey(DataSource source)
        => DataSource.SupportsUserPassword(source.Transport)
            ? TestDataSourceFormHandler.ProbeKey(TestDataSourceFormHandler.Fingerprint(
                source.Transport,
                source.Endpoint,
                source.SecondaryEndpoint,
                source.AuthMode == SourceAuthMode.UserPassword ? source.UserName : null))
            : "source:" + source.Id.ToString(CultureInfo.InvariantCulture);

    /// <summary>Журнал безпеки для перерваної клієнтом перевірки (AC-2): запис не залежить від токена запиту.</summary>
    internal static Task WriteCancelledAsync(
        IAuditWriter audit, IClock clock, int userId, string? correlationId, object details)
        => audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow, EventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(details), userId, correlationId),
            CancellationToken.None);

    /// <summary>Дочікується повислої проби у фоні: виняток спостережено, тривалість — у журнал, слот проби звільнено.</summary>
    private static void Abandon(
        Task<DataSourceTestResult> running, TimeProvider time, long started, ILogger logger, string dataSource,
        Action release)
        => _ = running.ContinueWith(
            finished =>
            {
                release();
                _ = finished.Exception; // спостережено: інакше UnobservedTaskException
                var elapsed = time.GetElapsedTime(started);
                LogOrphanFinished(logger, dataSource, elapsed, finished.Status);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>Попередня проба джерела ще висить після дедлайну — нова не стартує.</summary>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Перевірка з'єднання з джерелом {DataSource}: попередня проба ще не повернулась із драйвера після дедлайну {Seconds} с — нова не стартує (одна проба на джерело), відповідь — тайм-аут.")]
    private static partial void LogProbeStillOrphaned(ILogger logger, string dataSource, int seconds);

    /// <summary>Сирота тримала слот проби довше за межу — слот відібрано для нової проби.</summary>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Перевірка з'єднання з джерелом {DataSource}: попередня проба висить у драйвері вже {Age} — довше за межу сироти; слот проби відібрано, нова проба стартує поруч із повислою.")]
    private static partial void LogStaleProbeReclaimed(ILogger logger, string dataSource, TimeSpan age);

    /// <summary>Дедлайн перевірки спрацював раніше, ніж адаптер відповів.</summary>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Перевірка з'єднання з джерелом {DataSource} не відповіла за {Seconds} с (Sources:TestTimeoutSeconds): відповідь — тайм-аут, замок перевірки знято.")]
    private static partial void LogProbeTimedOut(ILogger logger, string dataSource, int seconds);

    /// <summary>Повисла після дедлайну проба нарешті завершилась.</summary>
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Перевірка з'єднання з джерелом {DataSource}: проба, покинута за дедлайном, завершилась через {Elapsed} ({Status}); її з'єднання закрито, а не повернуто в оренду.")]
    private static partial void LogOrphanFinished(ILogger logger, string dataSource, TimeSpan elapsed, TaskStatus status);

    /// <summary>Сама проба: адаптер обирається транспортом джерела (ФВ-11.2).</summary>
    private async Task<DataSourceTestResult> ProbeAsync(DataSource source, CancellationToken ct)
    {
        var adapter = adapters.FirstOrDefault(a => a.Transport == source.Transport);

        if (adapter is null)
        {
            return new DataSourceTestResult(
                false, FailureAdapterNotRegistered, 0, "integration.test.adapterNotRegistered");
        }

        try
        {
            try
            {
                var catalog = await adapter.DiscoverAsync(source.Id, ct).ConfigureAwait(false);

                return new DataSourceTestResult(true, null, catalog.Count);
            }
            catch (SourceNotConfiguredException missing)
                when (missing.CatalogOnly && adapter is IExternalConnectionCheck check)
            {
                // ⛔ AC-2: бракує лише запиту каталогу — це не відмова з'єднання. Перевіряємо саме з'єднання; його
                // відмова класифікується нижче, як і відмова каталогу. Факт «каталогу немає» — у журнал сервера.
                LogCatalogNotConfigured(logger, missing, source.Code);
                await check.CheckConnectionAsync(source.Id, ct).ConfigureAwait(false);

                return new DataSourceTestResult(true, null, 0, ConnectedNoCatalogKey);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Відмова джерела — це й є відповідь проби, а не аварія запиту.
        catch (Exception e)
#pragma warning restore CA1031
        {
            var category = Classify(e);

            // ⛔ Сирий текст — ЛИШЕ сюди (S3). Він потрібен тому, хто лагодить
            // з'єднання, і він же — відповідь сканера мережі, якщо віддати його
            // в тіло: «connection refused» проти «timeout» проти «TLS» проти
            // банера чужого сервера.
            LogProbeFailed(logger, source.Code, category, SafeLogException.Of(e, null));

            return Failed(category);
        }
    }

    /// <summary>Рядок серверного журналу з винятком адаптера — єдине місце його тексту.</summary>
    /// <param name="logger">Журнал.</param>
    /// <param name="dataSource">Код джерела.</param>
    /// <param name="category">Категорія, яку побачив клієнт.</param>
    /// <param name="error">⛔ R-02: безпечний запис винятку (тип, код, скрабоване повідомлення), не сам виняток.</param>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Перевірка з'єднання з джерелом {DataSource} не пройшла: {Category}; {Error}.")]
    internal static partial void LogProbeFailed(ILogger logger, string dataSource, string category, SafeLogException error);

    /// <summary>Каталогу в джерела немає — проба йде самим з'єднанням (AC-2).</summary>
    /// <param name="logger">Журнал.</param>
    /// <param name="error">Відмова каталогу з ключем налаштування, якого бракує.</param>
    /// <param name="dataSource">Код джерела.</param>
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Перевірка з'єднання з джерелом {DataSource}: запиту каталогу немає, перевіряється лише з'єднання.")]
    private static partial void LogCatalogNotConfigured(ILogger logger, Exception error, string dataSource);

    /// <summary>Виняток адаптера → одна з кількох категорій; текст винятку не читається.</summary>
    /// <remarks>
    /// ⚠ За ТИПОМ і кодом, а не за текстом: текст залежить від мови ОС і
    /// сервера. Порядок має значення: TLS-відмова приходить як
    /// <see cref="HttpRequestException"/> з <see cref="AuthenticationException"/>
    /// всередині, тож перевіряється раніше за «недоступність»; таймаут
    /// <c>HttpClient</c> — це <see cref="TaskCanceledException"/>, не
    /// скасування запиту (те відсіяне вище за <c>ct</c>).
    /// </remarks>
    /// <param name="error">Виняток адаптера.</param>
    public static string Classify(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var chain = new List<Exception>();

        for (var e = error; e is not null && chain.Count < 16; e = e.InnerException)
        {
            chain.Add(e);
        }

        // ✎ R-03: раніше за «auth» — це підтипи відмови автентифікації з власною дією для людини.
        if (chain.Exists(e => e is CredentialsUnreadableException))
        {
            return FailureCredentialsUnreadable;
        }

        if (chain.Exists(e => e is CredentialsRejectedException))
        {
            return FailureCredentialsRejected;
        }

        if (chain.Exists(e => e is SourceAuthenticationException))
        {
            return FailureAuth;
        }

        // ⚠ AC-3: раніше за «недоступне» — код у цих винятків той самий ECR-INT-0503, розрізняє тип.
        if (chain.Exists(e => e is SourceNotConfiguredException))
        {
            return FailureNotConfigured;
        }

        if (chain.Exists(e => e is AuthenticationException
                              || e is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }))
        {
            return FailureTls;
        }

        if (chain.Exists(e => e is TimeoutException or TaskCanceledException
                              || (e is SocketException socket && socket.SocketErrorCode == SocketError.TimedOut)
                              || (e is EcrException ecr && ecr.Details?.GetValueOrDefault("reason") is "timeout")))
        {
            return FailureTimeout;
        }

        if (chain.Exists(e => e is SourceQueryFailedException))
        {
            return FailureQuery;
        }

        if (chain.Exists(e => e is HttpRequestException or SocketException or DbException or IOException
                              || (e is EcrException ecr && ecr.ErrorCode == ErrorCodes.SourceUnavailable)))
        {
            return FailureUnreachable;
        }

        return FailureOther;
    }
}
