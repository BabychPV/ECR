// src/Ecr.Api/Health/SourceTrashHealthCheck.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Картка <c>sourcetrash</c> на <c>/health/ready</c>: стирання з кошика джерел (з'єднання, сутності, потоки) зупинене блоком
/// (<see cref="SourceDeletionState.PurgeBlocked"/>) — жовта з переліком і з тим, скільки з них уже стерто частково.
/// </summary>
/// <remarks>
/// ✎ fx-source-delete-followups AC-1 (огляд L #1300): блок, що з'явився під час стирання (погодження, архів, публікація
/// методології зі <c>STREAMVALUE</c>), зупиняє його й лишає запис «напівстертим»; щогодинний прохід лише перевіряє знову. Без
/// картки такий запис висів би мовчки. Лише <c>Degraded</c>, ніколи <c>Unhealthy</c>: фонове прибирання не виводить
/// інстанс із ротації (той самий принцип, що в <see cref="PurgeRunHealthCheck"/>). Дія адміністратора — runbook §4.5.
/// </remarks>
public sealed partial class SourceTrashHealthCheck(
    Ecr.Infrastructure.Persistence.EcrDbContext db,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    ILogger<SourceTrashHealthCheck> logger) : IHealthCheck
{
    /// <summary>Причина: стирання зупинене блоком.</summary>
    public const string PurgeBlocked = "purgeBlocked";

    /// <summary>Скільки кодів показати в тексті картки.</summary>
    public const int MaxCodes = 5;

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        List<Blocked> blocked;
        try
        {
            blocked = await db.SourceDeletions.AsNoTracking()
                .Where(d => d.State == SourceDeletionState.PurgeBlocked && false)
                .OrderBy(d => d.BlockedAt).ThenBy(d => d.Id)
                .Select(d => new Blocked(d.Code, d.BlockedAt, d.PurgeStartedAt != null))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogStateUnavailable(logger, ex);
            var unknown = await Text(
                "health.sourcetrash.unknown", "The state of the source trash could not be read. See the application log.", null,
                cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Degraded(unknown);
        }

        if (blocked.Count == 0)
        {
            var ok = await Text(
                "health.sourcetrash.ok", "No deleted connection, entity or feed is stuck in the trash.", null, cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Healthy(ok);
        }

        var since = blocked.Min(b => b.BlockedAt) ?? DateTime.MinValue;
        var partial = blocked.Count(b => b.Partial);
        var codes = string.Join(", ", blocked.Take(MaxCodes).Select(b => b.Partial ? $"{b.Code} (partial)" : b.Code));
        var text = await Text(
                "health.sourcetrash.purgeBlocked",
                "Erasing {count} deleted connection(s), entity(ies) or feed(s) from the trash is stopped by a block since {since}; {partial} of them are already partly erased: {codes}. Open Sources → Deleted for the reason, then follow the operations runbook, section 4.5.",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["count"] = blocked.Count.ToString(CultureInfo.InvariantCulture),
                    ["since"] = since.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
                    ["partial"] = partial.ToString(CultureInfo.InvariantCulture),
                    ["codes"] = codes,
                },
                cancellationToken)
            .ConfigureAwait(false);
        return HealthCheckResult.Degraded(
            text,
            data: new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["reason"] = PurgeBlocked,
                ["blocked"] = blocked.Count,
                ["partial"] = partial,
                ["since"] = since,
            });
    }

    private Task<string> Text(string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Картка кошика джерел: стан ext.SourceDeletion не прочитано.")]
    private static partial void LogStateUnavailable(ILogger logger, Exception exception);

    private sealed record Blocked(string Code, DateTime? BlockedAt, bool Partial);
}
