// src/Ecr.Api/Security/VerifyValidateRateLimitPolicies.cs

using System.Security.Claims;
using System.Threading.RateLimiting;
using Ecr.Api.Auth;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Security;

/// <summary>
/// Основа меж частоти «важких» POST-дій перевірки на КОРИСТУВАЧА: фіксоване хвилинне вікно без черги,
/// розділ — ідентифікатор користувача із заявки (за NAT адреса спільна), як у <see cref="SearchRateLimitPolicy"/>.
/// </summary>
/// <remarks>
/// L1-05 / P1-08 (аудит 09.10, рішення людини 11.10): 100 запитів на хвилину на користувача; понад межу —
/// 429 <c>ECR-REQ-0429</c> із <c>Retry-After</c> у секундах (спільний шлях <see cref="LoginRateLimiting.RejectAsync"/>).
/// Лічильник у пам'яті процесу: перезапуск скидає, на кількох вузлах межа діє на кожному окремо.
/// Анонім до цих ендпоінтів не доходить (401 до обмежувача); для надійності він ділить один «закритий» розділ.
/// </remarks>
public abstract class UserPerMinuteRateLimitPolicy : IRateLimiterPolicy<string>
{
    /// <summary>Запитів на хвилину на користувача, якщо конфігурація мовчить.</summary>
    public const int DefaultPermitPerMinute = 100;

    private const string AnonymousPartition = "anonymous";

    private readonly int _permit;
    private readonly string _detailKey;
    private readonly string _detailFallback;

    /// <summary>Створює політику.</summary>
    /// <param name="configuration">Конфігурація застосунку.</param>
    /// <param name="permitKey">Ключ конфігурації межі.</param>
    /// <param name="detailKey">Ключ каталогу подробиці відмови.</param>
    /// <param name="detailFallback">Запасна подробиця — коли каталог недоступний.</param>
    /// <param name="defaultPermit">Межа, коли конфігурація мовчить; типово <see cref="DefaultPermitPerMinute"/>.</param>
    protected UserPerMinuteRateLimitPolicy(
        IConfiguration configuration, string permitKey, string detailKey, string detailFallback,
        int defaultPermit = DefaultPermitPerMinute)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        _permit = configuration.GetValue(permitKey, defaultPermit);
        _detailKey = detailKey;
        _detailFallback = detailFallback;
    }

    /// <inheritdoc />
    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected =>
        (rejection, ct) => new ValueTask(LoginRateLimiting.RejectAsync(
            rejection, ErrorCodes.TooManyRequests, _detailKey, _detailFallback, ct));

    /// <inheritdoc />
    public RateLimitPartition<string> GetPartition(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var userId = httpContext.User.FindFirstValue(AuthenticationSetup.UserIdClaim);
        var key = string.IsNullOrEmpty(userId) ? AnonymousPartition : "user:" + userId;

        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = _permit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }
}

/// <summary>Межа <c>POST /api/v1/documents/{id}/validate</c> (P1-08): кожен прогін читає документ і дописує результат.</summary>
/// <remarks>
/// ✎ огляд #1078 (2): <c>POST …/revalidate</c> перевіряє до 13 місяців за запит — розділ користувача тепер у
/// <see cref="DocumentValidateBudget"/>, і той ендпоінт доплачує з того самого лічильника по дозволу за кожен місяць понад перший.
/// </remarks>
public sealed class DocumentValidateRateLimitPolicy
    : UserPerMinuteRateLimitPolicy, IRateLimiterPolicy<string>
{
    private readonly DocumentValidateBudget _budget;

    /// <summary>Політика зі спільним лічильником застосунку (DI).</summary>
    /// <param name="configuration">Конфігурація застосунку.</param>
    /// <param name="budget">Спільний лічильник прогонів перевірки.</param>
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public DocumentValidateRateLimitPolicy(IConfiguration configuration, DocumentValidateBudget budget)
        : base(configuration, PermitKey, DetailKey, DetailFallback)
    {
        ArgumentNullException.ThrowIfNull(budget);
        _budget = budget;
    }

    /// <summary>Політика з власним лічильником (тести межі).</summary>
    /// <param name="configuration">Конфігурація застосунку.</param>
    public DocumentValidateRateLimitPolicy(IConfiguration configuration)
        : this(configuration, new DocumentValidateBudget(configuration))
    {
    }

    /// <summary>Розділ користувача — лічильник із <see cref="DocumentValidateBudget"/>, спільний із <c>revalidate</c>.</summary>
    /// <param name="httpContext">Запит.</param>
    public new RateLimitPartition<string> GetPartition(HttpContext httpContext)
    {
        var key = DocumentValidateBudget.PartitionKeyOf(httpContext);
        return RateLimitPartition.Get(key, _budget.LimiterFor);
    }

    /// <summary>Ім'я політики для <c>[EnableRateLimiting]</c>.</summary>
    public const string PolicyName = "document-validate";

    /// <summary>Ключ конфігурації: межа за хвилину на користувача.</summary>
    public const string PermitKey = "Security:RateLimit:ValidatePermitPerMinute";

    /// <summary>Ключ каталогу подробиці відмови (повним літералом — так його шукає сторож каталогу).</summary>
    public const string DetailKey = "err.ECR-REQ-0429.tooManyValidations";

    /// <summary>Запасна подробиця відмови — коли каталог недоступний.</summary>
    public const string DetailFallback = "Too many document validation requests. Wait a moment and try again.";
}

/// <summary>
/// ✎ огляд #1078 (2): ОДИН лічильник прогонів перевірки на користувача на хвилину — і для <c>validate</c> (обмежувач ASP.NET бере
/// дозвіл на запит), і для <c>revalidate</c> (доплачує дозвіл за кожен місяць понад перший), тож 13 місяців однієї тихої
/// перевірки коштують 13 дозволів, як 13 окремих <c>validate</c>.
/// </summary>
/// <param name="configuration">Конфігурація застосунку (межа — <see cref="DocumentValidateRateLimitPolicy.PermitKey"/>).</param>
/// <param name="time">Clock; <c>null</c> - that of the system.</param>
/// <remarks>
/// I20: a number and a moment for each user instead of a limiter of the framework, which has a timer of its own and can't be dropped safely while
/// another request holds it. Not <c>BoundedCache</c>: a full one forgets everybody, also those at the limit.
/// </remarks>
public sealed class DocumentValidateBudget(IConfiguration configuration, TimeProvider? time = null)
{
    private readonly int _permit = (configuration ?? throw new ArgumentNullException(nameof(configuration)))
        .GetValue(DocumentValidateRateLimitPolicy.PermitKey, UserPerMinuteRateLimitPolicy.DefaultPermitPerMinute);

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, (long Start, int Used)> _minutes = new(StringComparer.Ordinal);
    private long _forgotAt = (time ?? TimeProvider.System).GetTimestamp();

    /// <summary>How many users it keeps now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _minutes.Count;
            }
        }
    }

    /// <summary>Ключ розділу: користувач із заявки; анонім — один закритий розділ.</summary>
    /// <param name="httpContext">Запит.</param>
    public static string PartitionKeyOf(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var userId = httpContext.User.FindFirstValue(AuthenticationSetup.UserIdClaim);
        return string.IsNullOrEmpty(userId) ? "anonymous" : "user:" + userId;
    }

    /// <summary>Лічильник розділу — обгортка, яку обмежувач ASP.NET не може звільнити (лічильник спільний).</summary>
    /// <param name="key">Ключ розділу.</param>
    public RateLimiter LimiterFor(string key) => new Shared(this, key);

    /// <summary>Доплата <paramref name="permits"/> дозволів із лічильника користувача запиту; <c>false</c> — межу вичерпано.</summary>
    /// <param name="httpContext">Запит.</param>
    /// <param name="permits">Скільки дозволів (0 — нічого).</param>
    public bool TryCharge(HttpContext httpContext, int permits)
    {
        if (permits <= 0)
        {
            return true;
        }

        using var lease = Take(PartitionKeyOf(httpContext), Math.Min(permits, _permit));
        return lease.IsAcquired;
    }

    /// <summary>Takes permits of the running minute of the user; the first request after it begins a new one.</summary>
    private Lease Take(string key, int permits)
    {
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            Forget(now);
            if (!_minutes.TryGetValue(key, out var minute) || _time.GetElapsedTime(minute.Start, now) >= Window)
            {
                minute = (now, 0);
            }

            if (minute.Used + permits > _permit)
            {
                return new Lease(Window - _time.GetElapsedTime(minute.Start, now));
            }

            _minutes[key] = (minute.Start, minute.Used + permits);
            return new Lease(null);
        }
    }

    /// <summary>
    /// Once a minute the users whose minute is over go: the next request of such a user begins a new minute anyway, so nobody who is being limited is
    /// forgotten. What stays are the users of the last two minutes.
    /// </summary>
    private void Forget(long now)
    {
        if (_time.GetElapsedTime(_forgotAt, now) < Window)
        {
            return;
        }

        _forgotAt = now;
        foreach (var key in _minutes.Where(m => _time.GetElapsedTime(m.Value.Start, now) >= Window).Select(m => m.Key).ToList())
        {
            _minutes.Remove(key);
        }
    }

    /// <summary>For how long nothing limits the user; <c>null</c> - his minute runs.</summary>
    private TimeSpan? IdleSince(string key)
    {
        lock (_gate)
        {
            if (!_minutes.TryGetValue(key, out var minute))
            {
                return TimeSpan.MaxValue;
            }

            var elapsed = _time.GetElapsedTime(minute.Start);
            return elapsed >= Window ? elapsed : null;
        }
    }

    /// <summary>ASP.NET Core keeps one for each user and drops it when it is idle; it holds no counter.</summary>
    private sealed class Shared(DocumentValidateBudget budget, string key) : RateLimiter
    {
        public override TimeSpan? IdleDuration => budget.IdleSince(key);

        public override RateLimiterStatistics? GetStatistics() => null;

        protected override RateLimitLease AttemptAcquireCore(int permitCount) => budget.Take(key, permitCount);

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
            => new(budget.Take(key, permitCount));
    }

    /// <summary>The answer; <paramref name="retryAfter"/> - refused, and when to try again.</summary>
    private sealed class Lease(TimeSpan? retryAfter) : RateLimitLease
    {
        private static readonly string[] Names = [MetadataName.RetryAfter.Name];

        public override bool IsAcquired => retryAfter is null;

        public override IEnumerable<string> MetadataNames => retryAfter is null ? [] : Names;

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = metadataName == MetadataName.RetryAfter.Name ? retryAfter : null;
            return metadata is not null;
        }
    }
}
