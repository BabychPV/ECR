// src/Ecr.Api/Auth/ActiveDirectoryEmailLookup.cs
using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text;
using Ecr.Application.Ports;
using Microsoft.Extensions.Caching.Memory;
using LdapScope = System.DirectoryServices.Protocols.SearchScope;

namespace Ecr.Api.Auth;

/// <summary>
/// ✎ integ-ad-email (рішення людини 16.12 «email з AD при вході»): атрибут <c>mail</c> облікового запису AD за SID —
/// LDAP-запитом до домену машини під обліковим записом служби.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Адаптер живе в API, а не в Infrastructure: бібліотека LDAP (<c>System.DirectoryServices.Protocols</c>) уже приходить
/// сюди разом із <c>Microsoft.AspNetCore.Authentication.Negotiate</c> — нового пакета й правки lock-файлів не треба.
/// </para>
/// <para>
/// ⛔ Ніколи не кидає і не триває довше за <see cref="Timeout"/>: машина поза доменом (WORKGROUP), недоступний контролер,
/// тайм-аут — <see cref="DirectoryEmailOutcome.Unavailable"/> і ОДИН рядок Information на користувача за час кешу, вхід
/// іде далі. Облікових даних AD не зберігає й не приймає. Знайдену адресу кешує на <see cref="CacheFor"/>, невдачу — на <see cref="MissCacheFor"/> за SID:
/// повторний вхід у межах сесії каталог не питає і не чекає тайм-аут удруге.
/// </para>
/// </remarks>
public sealed partial class ActiveDirectoryEmailLookup : IDirectoryEmailLookup
{
    /// <summary>Вимикач синхронізації (за замовчуванням увімкнено).</summary>
    public const string SyncKey = "Auth:Windows:SyncEmailFromDirectory";

    /// <summary>Межа одного пошуку.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    /// <summary>Скільки тримається ЗНАЙДЕНА адреса для одного SID.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromHours(8);

    /// <summary>
    /// ✎ огляд #1289: «немає адреси» чи «каталог недоступний» — лише 5 хв: заповнений в AD <c>mail</c> чи доступний знову
    /// домен підхоплюються наступним входом, а не через робочий день.
    /// </summary>
    public static readonly TimeSpan MissCacheFor = TimeSpan.FromMinutes(5);

    private readonly IConfiguration _configuration;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ActiveDirectoryEmailLookup> _logger;
    private readonly Func<string, CancellationToken, Task<string?>> _query;
    private readonly Func<string?> _domain;

    /// <summary>Продуктовий конструктор (DI).</summary>
    /// <param name="configuration">Конфігурація (вимикач).</param>
    /// <param name="cache">Кеш процесу.</param>
    /// <param name="logger">Журнал.</param>
    public ActiveDirectoryEmailLookup(
        IConfiguration configuration, IMemoryCache cache, ILogger<ActiveDirectoryEmailLookup> logger)
        : this(configuration, cache, logger, QueryLdapAsync, MachineDomain)
    {
    }

    /// <summary>Шви для тестів: запит LDAP і домен машини підставні (DI бачить лише публічний конструктор).</summary>
    /// <param name="configuration">Конфігурація.</param>
    /// <param name="cache">Кеш.</param>
    /// <param name="logger">Журнал.</param>
    /// <param name="query">Запит «SID → mail».</param>
    /// <param name="domain">Домен машини; <c>null</c> — поза доменом.</param>
    public static ActiveDirectoryEmailLookup WithSeams(
        IConfiguration configuration, IMemoryCache cache, ILogger<ActiveDirectoryEmailLookup> logger,
        Func<string, CancellationToken, Task<string?>> query, Func<string?> domain)
        => new(configuration, cache, logger, query, domain);

    private ActiveDirectoryEmailLookup(
        IConfiguration configuration, IMemoryCache cache, ILogger<ActiveDirectoryEmailLookup> logger,
        Func<string, CancellationToken, Task<string?>> query, Func<string?> domain)
    {
        _configuration = configuration;
        _cache = cache;
        _logger = logger;
        _query = query;
        _domain = domain;
    }

    /// <inheritdoc />
    public async Task<DirectoryEmailResult> FindEmailAsync(string sid, CancellationToken ct)
    {
        if (!_configuration.GetValue(SyncKey, defaultValue: true))
        {
            return new DirectoryEmailResult(DirectoryEmailOutcome.Disabled);
        }

        if (string.IsNullOrWhiteSpace(sid))
        {
            return new DirectoryEmailResult(DirectoryEmailOutcome.NotFound);
        }

        var key = "ad-mail:" + sid.ToUpperInvariant();
        if (_cache.TryGetValue(key, out DirectoryEmailResult? cached) && cached is not null)
        {
            return cached;
        }

        var result = await LookupAsync(sid, ct).ConfigureAwait(false);
        _cache.Set(key, result, result.Outcome == DirectoryEmailOutcome.Found ? CacheFor : MissCacheFor);
        return result;
    }

    private async Task<DirectoryEmailResult> LookupAsync(string sid, CancellationToken ct)
    {
        var domain = _domain();
        if (string.IsNullOrWhiteSpace(domain))
        {
            LogUnavailable(_logger, "машина не в домені");
            return new DirectoryEmailResult(DirectoryEmailOutcome.Unavailable);
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Timeout);
            var email = await _query(sid, limit.Token).WaitAsync(Timeout, ct).ConfigureAwait(false);

            return string.IsNullOrWhiteSpace(email)
                ? new DirectoryEmailResult(DirectoryEmailOutcome.NotFound)
                : new DirectoryEmailResult(DirectoryEmailOutcome.Found, email.Trim());
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            var reason = "тайм-аут " + Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " с";
            LogUnavailable(_logger, reason);
            return new DirectoryEmailResult(DirectoryEmailOutcome.Unavailable);
        }
#pragma warning disable CA1031 // Пошта з AD — не умова входу: будь-який збій LDAP = «недоступно».
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            // ✎ огляд #1289 (PII): лише тип — текст винятку LDAP містить імена серверів і облікових записів.
            var reason = ex.GetType().Name;
            LogUnavailable(_logger, reason);
            return new DirectoryEmailResult(DirectoryEmailOutcome.Unavailable);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Пошта з AD недоступна ({Reason}); вхід триває без змін. Вимкнути спробу — " + SyncKey + "=false.")]
    private static partial void LogUnavailable(ILogger logger, string reason);

    /// <summary>DNS-домен машини; порожньо — WORKGROUP або не Windows.</summary>
    private static string? MachineDomain()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var name = IPGlobalProperties.GetIPGlobalProperties().DomainName;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>LDAP: <c>(objectSid=…)</c> від кореня домену, лише атрибут <c>mail</c>; прив'язка — під службою.</summary>
    private static Task<string?> QueryLdapAsync(string sid, CancellationToken ct)
        => Task.Run<string?>(
            () =>
            {
                using var connection = new LdapConnection(new LdapDirectoryIdentifier((string?)null))
                {
                    AuthType = AuthType.Negotiate,
                    Timeout = Timeout,
                };
                connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
                connection.Bind();
                ct.ThrowIfCancellationRequested();

                var root = (SearchResponse)connection.SendRequest(
                    new SearchRequest(null, "(objectClass=*)", LdapScope.Base, "defaultNamingContext"), Timeout);
                var baseDn = root.Entries.Count == 0
                    ? null
                    : root.Entries[0].Attributes["defaultNamingContext"]?[0] as string;
                if (string.IsNullOrEmpty(baseDn))
                {
                    return null;
                }

                ct.ThrowIfCancellationRequested();
                var request = new SearchRequest(baseDn, "(objectSid=" + EscapedSid(sid) + ")", LdapScope.Subtree, "mail")
                {
                    SizeLimit = 1,
                    TimeLimit = Timeout,
                };
                var found = (SearchResponse)connection.SendRequest(request, Timeout);

                return found.Entries.Count == 0 ? null : found.Entries[0].Attributes["mail"]?[0] as string;
            },
            ct);

    /// <summary>SID у двійковому вигляді, кожен байт — <c>\hh</c> (фільтр LDAP).</summary>
    /// <remarks>
    /// ⚠ Розбір вручну, без <c>SecurityIdentifier</c> (лише Windows): формат двійкового SID — ревізія, кількість
    /// підвладдя, 6 байтів влади (big-endian), далі по 4 байти кожного підвладдя (little-endian).
    /// </remarks>
    /// <exception cref="FormatException">Рядок не є SID виду <c>S-1-…</c>.</exception>
    public static string EscapedSid(string sid)
    {
        var parts = sid.Trim().Split('-');
        if (parts.Length < 3 || !string.Equals(parts[0], "S", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("Not a SID.");
        }

        var subAuthorities = parts.Length - 3;
        var bytes = new byte[8 + (4 * subAuthorities)];
        bytes[0] = byte.Parse(parts[1], CultureInfo.InvariantCulture);
        bytes[1] = checked((byte)subAuthorities);
        var authority = ulong.Parse(parts[2], CultureInfo.InvariantCulture);
        for (var i = 0; i < 6; i++)
        {
            bytes[7 - i] = (byte)(authority >> (8 * i));
        }

        for (var k = 0; k < subAuthorities; k++)
        {
            var value = uint.Parse(parts[3 + k], CultureInfo.InvariantCulture);
            BitConverter.TryWriteBytes(bytes.AsSpan(8 + (4 * k), 4), value);
            if (!BitConverter.IsLittleEndian)
            {
                bytes.AsSpan(8 + (4 * k), 4).Reverse();
            }
        }

        var text = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            text.Append('\\').Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }
}
