using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// PI-FLOW-C2 (AC-9): вʼюхи, з якої читає сутність, немає в PI (ER-I-02: шаблони Permit*, Methodology, Formula_El,
/// Settings, HSE_Land_* зникають з AF після переходу) — подія покриття <see cref="CollectionCoverage.SourceDataRefused"/>
/// з ключем <c>coverageEvents.sourceViewMissing</c>.
/// </summary>
/// <remarks>
/// ⛔ Задача після події завершується відмовою (виняток летить далі): записи довідника, рядки подій і watermark не
/// змінюються — «вʼюхи немає» не означає «усі дані зникли». Подія дедуплікується в межах години (як пропуск залежності).
/// </remarks>
public static class SourceViewMissingEvent
{
    /// <summary>Ключ тексту події покриття.</summary>
    public const string CoverageKey = "coverageEvents.sourceViewMissing";

    /// <summary>Чи це відмова «вʼюхи немає»; <paramref name="view"/> — її ім'я.</summary>
    /// <param name="error">Виняток адаптера.</param>
    /// <param name="view">Ім'я вʼюхи з відмови.</param>
    public static bool IsViewMissing(Exception error, out string? view)
    {
        view = null;
        if (error is not EcrException refusal
            || refusal.Details is not { } details
            || !details.TryGetValue("messageKey", out var key)
            || !string.Equals(key as string, IExternalDataSource.ViewMissingKey, StringComparison.Ordinal))
        {
            return false;
        }

        view = details.TryGetValue("view", out var name) ? name as string : null;
        return true;
    }

    /// <summary>Пише подію покриття «вʼюхи немає».</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="clock">Годинник.</param>
    /// <param name="sourceEntityId">Сутність.</param>
    /// <param name="view">Ім'я вʼюхи.</param>
    /// <param name="ct">Скасування.</param>
    public static Task<bool> RecordAsync(EcrDbContext db, IClock clock, int sourceEntityId, string? view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(clock);

        var now = clock.UtcNow;
        var slot = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);

        return new CollectionStore(db, clock).RecordCoverageEventAsync(
            sourceEntityId,
            sourcePath: view,
            slot,
            slot,
            CollectionCoverage.SourceDataRefused,
            "sourceViewMissing",
            new JobProgressMessageEnvelope(
                CoverageKey,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["view"] = view ?? "—" }),
            ct);
    }
}
