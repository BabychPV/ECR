// src/Ecr.Infrastructure/Jobs/RecalculationRevalidation.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE (C2, квіз людини 04.12: «усе автоматично»): після УСПІШНОГО прогону <see cref="RecalculationJob"/>
/// — тиха повторна перевірка саме перерахованих місяців документа (не місяця на екрані клієнта): новий
/// <c>wf.ValidationResult</c>, тож Issues/«Перевірити» без ручних кнопок показують стан після перерахунку.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Лише місяці, що ВЖЕ мають збережену перевірку (кеш, як <c>PermitHistoryRevalidation</c>): місяць, якого ніхто не
/// перевіряв, неперевіреним і лишається — нічого не вигадується, а нічний перерахунок проєкту не перетворюється на перевірку
/// кожного документа. Задача не змінює даних — лише пише підсумок перевірки.
/// </para>
/// <para>
/// ⚠ Окрема область DI: свій контекст бази, щоб трекер прогону й збереження підсумку не перетинались. Збій — у журнал: прогін
/// уже закомічено, а застарілу перевірку чесно позначає читання (<see cref="SheetMonthState.Reconcile"/>).
/// </para>
/// </remarks>
public sealed partial class RecalculationRevalidation(
    IServiceScopeFactory scopes, ILogger<RecalculationRevalidation>? logger = null) : IRecalculationRevalidation
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Стеля місяців однієї повторної перевірки (рік документа — 12; запобіжник для перерахунку проєкту).</summary>
    public const int MaxMonths = 24;

    /// <inheritdoc />
    public async Task<int> RevalidateAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodsByDocument);
        if (periodsByDocument.Count == 0)
        {
            return 0;
        }

        var done = 0;
        await using var scope = scopes.CreateAsyncScope();
        var results = scope.ServiceProvider.GetRequiredService<IValidationResultStore>();
        var validate = scope.ServiceProvider.GetRequiredService<ValidateDocumentHandler>();
        foreach (var (documentId, periods) in periodsByDocument.OrderBy(p => p.Key))
        {
            foreach (var period in periods.Distinct().Order().Take(MaxMonths))
            {
                try
                {
                    if (await SheetMonthState.LatestValidationAsync(results, documentId, period, ct).ConfigureAwait(false) is null)
                    {
                        continue;
                    }

                    await validate.RevalidateAsSystemAsync(documentId, new PeriodKey(period), ct).ConfigureAwait(false);
                    done++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogRevalidationFailed(_logger, documentId, period, ex);
                }
            }
        }

        return done;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Тиха повторна перевірка документа {DocumentId} за {Period} після перерахунку не вдалася; Issues позначать її застарілою.")]
    private static partial void LogRevalidationFailed(ILogger logger, long documentId, int period, Exception exception);
}
