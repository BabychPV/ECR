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
public sealed class DocumentValidateBudget(IConfiguration configuration)
{
    private readonly int _permit = (configuration ?? throw new ArgumentNullException(nameof(configuration)))
        .GetValue(DocumentValidateRateLimitPolicy.PermitKey, UserPerMinuteRateLimitPolicy.DefaultPermitPerMinute);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RateLimiter> _limiters = new(StringComparer.Ordinal);

    /// <summary>How many users it keeps now.</summary>
    public int Count => _limiters.Count;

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
    public RateLimiter LimiterFor(string key) => new Shared(Inner(key));

    /// <summary>Доплата <paramref name="permits"/> дозволів із лічильника користувача запиту; <c>false</c> — межу вичерпано.</summary>
    /// <param name="httpContext">Запит.</param>
    /// <param name="permits">Скільки дозволів (0 — нічого).</param>
    public bool TryCharge(HttpContext httpContext, int permits)
    {
        if (permits <= 0)
        {
            return true;
        }

        using var lease = Inner(PartitionKeyOf(httpContext)).AttemptAcquire(Math.Min(permits, _permit));
        return lease.IsAcquired;
    }

    private RateLimiter Inner(string key) => _limiters.GetOrAdd(key, _ => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
    {
        PermitLimit = _permit,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true,
    }));

    private sealed class Shared(RateLimiter inner) : RateLimiter
    {
        public override TimeSpan? IdleDuration => null;

        public override RateLimiterStatistics? GetStatistics() => inner.GetStatistics();

        protected override RateLimitLease AttemptAcquireCore(int permitCount) => inner.AttemptAcquire(permitCount);

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
            => inner.AcquireAsync(permitCount, cancellationToken);
    }
}
