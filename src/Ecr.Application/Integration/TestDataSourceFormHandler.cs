// src/Ecr.Application/Integration/TestDataSourceFormHandler.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Integration;

/// <summary>Незбережені значення форми для перевірки з'єднання (P-1126-SRCCRED §13.1).</summary>
/// <param name="SourceId">Джерело, чий збережений пароль можна підставити при НЕЗМІНЕНІЙ цілі; <c>null</c> — нове.</param>
/// <param name="Transport">Транспорт (лише PiSqlClient і Sql).</param>
/// <param name="Endpoint">Рядок з'єднання.</param>
/// <param name="SecondaryEndpoint">Запасна адреса.</param>
/// <param name="Catalog">Каталог.</param>
/// <param name="AuthMode">Режим входу.</param>
/// <param name="UserName">Логін.</param>
/// <param name="Password">Пароль з форми.</param>
/// <remarks>✎ source-test-hang (2026-12-09): причини більше немає — перевірка не вводить її і не пише.</remarks>
public sealed record DataSourceFormTest(
    int? SourceId, ExternalTransport Transport, string? Endpoint, string? SecondaryEndpoint, string? Catalog,
    SourceAuthMode AuthMode, string? UserName, SecretString? Password);

/// <summary>
/// Пауза перевірок цілі після відмов входу поспіль (Q-15: поріг блокування облікового запису AF ~20): після
/// <see cref="MaxConsecutiveFailures"/> відмов автентифікації поспіль ціль не перевіряється <see cref="Pause"/>.
/// </summary>
/// <remarks>⚠ Синглтон процесу, як <see cref="SourceProbeGate"/>: перевірка — дія адміністратора, не збір.</remarks>
public sealed class SourceTargetLockout
{
    /// <summary>Скільки відмов входу поспіль ставлять ціль на паузу.</summary>
    public const int MaxConsecutiveFailures = 3;

    /// <summary>Тривалість паузи.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(15);

    /// <summary>
    /// I20: how many targets are kept. A full list forgets the one that failed longest ago and is not paused: its failures are counted anew. A paused
    /// one stays until its pause is over; three failures for each and the limit of the checks keep their number small. Not <c>BoundedCache</c>: a
    /// full one forgets everything, also the pauses.
    /// </summary>
    public const int MaxTargets = 1_000;

    private readonly object gate = new();
    private readonly Dictionary<string, (int Failures, DateTime? Until, DateTime At)> targets = new(StringComparer.Ordinal);

    /// <summary>How many targets it keeps now.</summary>
    public int Count
    {
        get
        {
            lock (gate)
            {
                return targets.Count;
            }
        }
    }

    /// <summary>Чи ціль зараз на паузі.</summary>
    public bool IsPaused(string target, DateTime utcNow)
    {
        lock (gate)
        {
            return targets.TryGetValue(target, out var state) && state.Until is { } until && until > utcNow;
        }
    }

    /// <summary>Ще одна відмова входу; третя поспіль ставить паузу.</summary>
    public void RecordFailure(string target, DateTime utcNow)
    {
        lock (gate)
        {
            if (targets.TryGetValue(target, out var state))
            {
                targets[target] = state.Failures + 1 >= MaxConsecutiveFailures
                    ? (0, utcNow + Pause, utcNow)
                    : (state.Failures + 1, state.Until, utcNow);
                return;
            }

            if (targets.Count >= MaxTargets
                && targets.Where(t => t.Value.Until is not { } until || until <= utcNow).OrderBy(t => t.Value.At).Select(t => t.Key).FirstOrDefault() is { } oldest)
            {
                targets.Remove(oldest);
            }

            targets[target] = (1, null, utcNow);
        }
    }

    /// <summary>Успішний вхід обнуляє лічильник.</summary>
    public void RecordSuccess(string target)
    {
        lock (gate)
        {
            targets.Remove(target);
        }
    }
}

/// <summary>
/// Перевірка з'єднання з НЕЗБЕРЕЖЕНИХ значень форми (P-1126-SRCCRED §13.1, AC-11a..e). Право <c>Integration.Manage</c>.
/// Нічого не зберігає.
/// </summary>
/// <remarks>
/// ⛔ Захисти: (a) та сама валідація адреси, що при збереженні; (b) пароль — з тіла, збережений — лише за
/// <c>sourceId</c> при незмінній цілі й логіні; (c) <c>Integration.Manage</c>; (d) межа частоти — на рівні API;
/// (e) ворота за користувачем і ціллю, а не за id; (f) журнал без адреси й пароля; (g) відповідь — лише категорія;
/// (h) відмова входу з тіла не ставить мітку джерелу, але рахується в паузі цілі (Q-15).
/// </remarks>
public sealed partial class TestDataSourceFormHandler(
    IDataSourceStore store,
    IEnumerable<IExternalConnectionProbe> probes,
    SaveDataSourceHandler validator,
    SourceProbeGate gate,
    SourceTargetLockout lockout,
    IAccessDecisionService access,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<TestDataSourceFormHandler> logger,
    IDataSourceCredentialResolver? credentials = null,
    IDataSourceCredentialRejections? rejections = null,
    SourceTestPolicy? policy = null,
    IEnumerable<IExternalDataSource>? adapters = null)
{
    private readonly SourceTestPolicy deadline = policy ?? SourceTestPolicy.Default;

    /// <summary>Ключ: з тіла перевіряються лише PiSqlClient і Sql.</summary>
    public const string TransportKey = "err.ECR-REQ-0422.dataSourceTestTransport";

    /// <summary>Ключ: ціль на паузі після відмов входу поспіль (429).</summary>
    public const string TargetPausedKey = "err.ECR-REQ-0429.sourceTestTargetPaused";

    /// <summary>Перевіряє з'єднання; відмова джерела — відповідь, а не виняток.</summary>
    public async Task<DataSourceTestResult> HandleAsync(DataSourceFormTest form, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(form);

        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct).ConfigureAwait(false);

        if (!DataSource.SupportsUserPassword(form.Transport))
        {
            throw ListDataSourcesHandler.Invalid(TransportKey, "Only PiSqlClient and Sql are checked from the form body.");
        }

        // L7: невідомий режим входу — відмова, а не «Windows за замовчуванням».
        if (!Enum.IsDefined(form.AuthMode))
        {
            throw Invalid(DataSourceCredentialRules.CredentialsInvalidKey, "authMode");
        }

        var stored = form.SourceId is { } id ? await ListDataSourcesHandler.FindAsync(store, id, ct).ConfigureAwait(false) : null;
        var code = stored?.Code ?? "FORM_TEST";

        var (endpoint, spare) = await validator
            .ValidateConnectionAsync(code, form.Transport, form.Endpoint, form.SecondaryEndpoint, form.Catalog, ct)
            .ConfigureAwait(false);

        var (resolvedCredentials, userName, outcome, storedUsed) = Credentials(form, stored, endpoint, spare);

        var target = Fingerprint(form.Transport, endpoint, spare, userName);
        var gateKey = profile.UserId.ToString(CultureInfo.InvariantCulture) + "|" + target;

        if (lockout.IsPaused(target, clock.UtcNow))
        {
            throw new BusinessRuleException(
                ErrorCodes.TooManyRequests,
                "Ціль кілька разів поспіль відмовила у вході: перевірки на паузі.",
                new Dictionary<string, object?> { ["messageKey"] = TargetPausedKey });
        }

        if (!gate.TryBegin(gateKey))
        {
            throw new BusinessRuleException(
                TestDataSourceConnectionHandler.AlreadyRunningErrorCode,
                "Перевірка цієї цілі вже виконується.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-JOB-0409.dataSourceTestRunning", ["code"] = code });
        }

        DataSourceTestResult result;
        bool timedOut;
        try
        {
            // ⛔ source-test-hang: дедлайн поверх проби — замок цілі знімається за ним, а не за драйвером.
            (result, timedOut) = outcome is { } failed
                ? (TestDataSourceConnectionHandler.Failed(failed), false)
                : await TestDataSourceConnectionHandler.WithDeadlineAsync(
                        deadline,
                        token => ProbeAsync(form, code, endpoint, spare, resolvedCredentials, target, storedUsed, stored, token),
                        logger,
                        code,
                        gate,
                        ProbeKey(target),
                        ct)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // ⛔ fx-source-test-orphans AC-2: клієнт перервав запит — слід перевірки в журналі безпеки однаково лишається.
            await TestDataSourceConnectionHandler.WriteCancelledAsync(
                    audit, clock, profile.UserId, currentUser.CorrelationId,
                    new { id = form.SourceId, unsaved = true, ok = false, timedOut = false, cancelled = true })
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            gate.End(gateKey);
        }

        // ⛔ (f): факт і підсумок — без адреси, логіна й пароля.
        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow, TestDataSourceConnectionHandler.EventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(new { id = form.SourceId, unsaved = true, ok = result.Ok, timedOut }),
                profile.UserId, currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Облікові дані перевірки: з тіла; збережені — лише того самого джерела при незмінних цілі й логіні (b).
    /// </summary>
    /// <returns>
    /// Облікові дані; логін; категорія відмови без з'єднання (<c>credentialsRejected</c>/<c>credentialsUnreadable</c>)
    /// або <c>null</c>; збережене джерело, чий пароль підставлено (йому — мітка відмови, M1).
    /// </returns>
    private (ResolvedCredentials? Credentials, string? UserName, string? Outcome, DataSource? StoredUsed) Credentials(
        DataSourceFormTest form, DataSource? stored, string endpoint, string? spare)
    {
        if (form.AuthMode != SourceAuthMode.UserPassword)
        {
            return (null, null, null, null);
        }

        DataSourceCredentialRules.RequireConnectionStringForPassword(form.Transport, endpoint, "endpoint");
        DataSourceCredentialRules.RequireConnectionStringForPassword(form.Transport, spare, "secondaryEndpoint");

        var userName = form.UserName?.Trim();
        if (!DataSourceCredentialRules.IsValidUserName(userName))
        {
            throw Invalid(DataSourceCredentialRules.CredentialsInvalidKey, "userName");
        }

        DataSourceCredentialRules.RequireDriverSafe(form.Transport, userName, "userName");

        if (form.Password is { } password)
        {
            if (!DataSourceCredentialRules.IsValidPassword(password))
            {
                throw Invalid(DataSourceCredentialRules.CredentialsInvalidKey, "password");
            }

            DataSourceCredentialRules.RequireDriverSafe(form.Transport, password.Reveal(), "password");

            return (new ResolvedCredentials(userName!, password), userName, null, null);
        }

        var sameTarget = stored is { AuthMode: SourceAuthMode.UserPassword, HasPassword: true }
                         && string.Equals(stored.UserName, userName, StringComparison.Ordinal)
                         && DataSourceAddress.SameTarget(
                             stored.Transport, stored.Endpoint, stored.SecondaryEndpoint, form.Transport, endpoint, spare);

        if (!sameTarget)
        {
            throw Invalid(DataSourceCredentialRules.PasswordReentryRequiredKey, "password");
        }

        // ⛔ R-03: збережений пароль уже відхилено — до драйвера не йдемо й не розшифровуємо.
        if (stored!.CredentialsRejectedAt is not null)
        {
            return (null, userName, TestDataSourceConnectionHandler.FailureCredentialsRejected, null);
        }

        // ⛔ L1: пароль не розшифровується — категорія й запис у журналі безпеки, а не 502.
        try
        {
            var resolved = (credentials ?? throw new CredentialsUnreadableException(stored.Code)).Resolve(stored);
            return (resolved, userName, null, stored);
        }
        catch (CredentialsUnreadableException)
        {
            return (null, userName, TestDataSourceConnectionHandler.FailureCredentialsUnreadable, null);
        }
    }

    private async Task<DataSourceTestResult> ProbeAsync(
        DataSourceFormTest form, string code, string endpoint, string? spare, ResolvedCredentials? resolved,
        string target, DataSource? storedUsed, DataSource? stored, CancellationToken ct)
    {
        var probe = probes.FirstOrDefault(p => p.Transport == form.Transport);
        if (probe is null)
        {
            return TestDataSourceConnectionHandler.Failed(TestDataSourceConnectionHandler.FailureAdapterNotRegistered);
        }

        // Ефемерна сутність: не додається в контекст і не зберігається.
        var spec = new DataSource(
            EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }),
            form.Transport, endpoint, SaveDataSourceHandler.SecretNamePrefix + code);
        spec.Configure(spare, string.IsNullOrWhiteSpace(form.Catalog) ? null : form.Catalog.Trim(), 1);

        try
        {
            await probe.ProbeAsync(spec, resolved, ct).ConfigureAwait(false);
            lockout.RecordSuccess(target);

            return new DataSourceTestResult(true, null, await CatalogSizeAsync(form, endpoint, spare, storedUsed, stored, ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Відмова джерела — це й є відповідь перевірки.
        catch (Exception e)
#pragma warning restore CA1031
        {
            var category = TestDataSourceConnectionHandler.Classify(e);

            if (category == TestDataSourceConnectionHandler.FailureAuth)
            {
                lockout.RecordFailure(target, clock.UtcNow);

                // ⛔ M1: підставлено ЗБЕРЕЖЕНИЙ пароль — це та сама відмова, що й у збору: мітка джерелу (R-03).
                if (storedUsed is not null)
                {
                    await SourceCredentialRejection.ReportAsync(rejections, storedUsed, logger).ConfigureAwait(false);
                }
            }

            TestDataSourceConnectionHandler.LogProbeFailed(
                logger, code, category, SafeLogException.Of(e, null, resolved?.Password.Reveal(), resolved?.UserName));

            return TestDataSourceConnectionHandler.Failed(category);
        }
    }

    /// <summary>
    /// ✎ fx-live-b64-meds AC-1: розмір каталогу — тим самим <c>DiscoverAsync</c>, що й «Test connection» збереженого джерела
    /// (раніше форма завжди казала «0 сутностей»). Каталог читається за id збереженого джерела, тож лише коли форма не
    /// змінила ціль, каталог, режим входу й пароль; інакше (нове чи змінене джерело) каталог невідомий — 0, як і було.
    /// </summary>
    private async Task<int> CatalogSizeAsync(
        DataSourceFormTest form, string endpoint, string? spare, DataSource? storedUsed, DataSource? stored, CancellationToken ct)
    {
        var adapter = adapters?.FirstOrDefault(a => a.Transport == form.Transport);
        var unchanged = adapter is not null
                        && stored is not null
                        && stored.Transport == form.Transport
                        && stored.AuthMode == form.AuthMode
                        && (form.AuthMode == SourceAuthMode.Windows || storedUsed is not null)
                        && string.Equals(
                            string.IsNullOrWhiteSpace(stored.Catalog) ? null : stored.Catalog.Trim(),
                            string.IsNullOrWhiteSpace(form.Catalog) ? null : form.Catalog.Trim(),
                            StringComparison.Ordinal)
                        && DataSourceAddress.SameTarget(
                            stored.Transport, stored.Endpoint, stored.SecondaryEndpoint, form.Transport, endpoint, spare);
        if (!unchanged)
        {
            return 0;
        }

        try
        {
            var catalog = await adapter!.DiscoverAsync(stored!.Id, ct).ConfigureAwait(false);
            return catalog.Count(d => d.Kind != SourceCatalogKinds.Truncated);
        }
        catch (SourceNotConfiguredException)
        {
            // Каталогу в джерела немає (AC-2 збереженого): з'єднання вже перевірено, розмір — 0.
            return 0;
        }
    }

    /// <summary>
    /// Відбиток цілі для паузи й воріт: НОРМАЛІЗОВАНИЙ обліковий запис і хости — без самих значень у пам'яті.
    /// </summary>
    /// <remarks>
    /// ⛔ H1: обліковий запис блокує AF, а не текст рядка з'єднання. Тому ключ — логін у нижньому регістрі без
    /// <c>DOMAIN\</c> і <c>@realm</c> плюс хости (політикою адреси, у нижньому регістрі, без порядку). Регістр, префікс
    /// домену чи зайвий ключ (<c>;Timeout=15</c>) паузу не обходять.
    /// </remarks>
    internal static string Fingerprint(ExternalTransport transport, string endpoint, string? spare, string? userName)
    {
        var hosts = new[] { endpoint, spare }
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .SelectMany(a => (transport == ExternalTransport.Sql
                ? DataSourceEndpointPolicy.SqlClientHostsOf(a!)
                : DataSourceEndpointPolicy.SqlHostsOf(a!)) ?? [a!])
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        var text = string.Join("\u001f", hosts) + "\u001e" + Principal(userName);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// Ключ слота проби з форми — відбиток ЦІЛІ (хости + обліковий запис), а не користувача: сирота блокує повторні
    /// спроби входу в ту саму ціль від будь-кого (fx-source-test-orphans AC-1). ✎ L-рев'ю #1092: той самий ключ бере й
    /// перевірка збереженого джерела (<see cref="TestDataSourceConnectionHandler.ProbeKey"/>).
    /// </summary>
    internal static string ProbeKey(string target) => "target:" + target;

    /// <summary>Обліковий запис без регістру, домену (<c>DOMAIN\user</c>) і області (<c>user@realm</c>).</summary>
    internal static string Principal(string? userName)
    {
        var name = (userName ?? string.Empty).Trim();
        var slash = name.LastIndexOf('\\');
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        var at = name.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            name = name[..at];
        }

        return name.ToLowerInvariant();
    }

    private static BusinessRuleException Invalid(string messageKey, string field)
        => new(
            ErrorCodes.RequestInvalid, "Облікові дані перевірки недопустимі або пароль треба ввести заново.",
            new Dictionary<string, object?> { ["messageKey"] = messageKey, ["field"] = field });
}
