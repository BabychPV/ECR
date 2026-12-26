// src/Ecr.Infrastructure/Jobs/OpenedPeriodRecalculation.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ D-575: реалізація <see cref="IOpenedPeriodRecalculation"/> — <see cref="ICalculationTrigger.RequestAsync(long, PeriodKey, CancellationToken)"/> (ціль
/// <c>doc{id}-p{період}-auto</c>, лише не затверджені аркуші, B83) для кожного документа проєкту з таблицями в періоді.
/// </summary>
/// <remarks>
/// ⚠ Без стелі кількості документів: обрізання мовчки лишило б частину місяця непорахованою (урок «стеля 5000»
/// прив'язок). Документів проєкту — одиниці-десятки, запит один на період.
/// </remarks>
public sealed partial class OpenedPeriodRecalculation(
    EcrDbContext db,
    ICalculationTrigger trigger,
    ILogger<OpenedPeriodRecalculation>? logger = null) : IOpenedPeriodRecalculation
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    /// <inheritdoc />
    public async Task RequestAsync(int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (periodKeys.Count == 0)
        {
            return;
        }

        try
        {
            await RequestOrThrowAsync(projectId, periodKeys, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(_logger, projectId, ex);
        }
    }

    /// <summary>
    /// The same request, but a failure throws: the <c>OpenedPeriod</c> recalculation intent (integ-recalc-self-heal) is then
    /// retried by the outbox dispatcher.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="periodKeys">Opened periods.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task RequestOrThrowAsync(int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        foreach (var key in periodKeys.Distinct().Order())
        {
            // DISTINCT DocumentId: перерахунок документа сам рахує оригінал і кожну копію аркуша (RS).
            var documentIds = await db.TableInstances
                .AsNoTracking()
                .Where(i => i.PeriodKeyValue == key
                            && db.Documents.Any(d => d.Id == i.DocumentId && d.ProjectId == projectId))
                .Select(i => i.DocumentId)
                .Distinct()
                .OrderBy(id => id)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            // ✎ integ-calc-trigger-batch (D-118): усі документи періоду — одним пакетним викликом (ті самі пари й правило,
            // читання рішення — сталою кількістю звернень, а не ≈ 4 на документ: проєкт Land — сотні документів).
            if (documentIds.Count > 0)
            {
                await trigger
                    .RequestManyAsync([.. documentIds.Select(id => new CalculationTarget(id, new PeriodKey(key)))], SourceDocumentChangeHook.NothingTaken, CascadeOrigins.System, ct)
                    .ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "D-575: проєкт {ProjectId} — перерахунок відкритого періоду не поставлено; стани вже збережено, "
            + "формули місяця порахує нічний розклад або перша правка.")]
    private static partial void LogFailed(ILogger logger, int projectId, Exception exception);
}
