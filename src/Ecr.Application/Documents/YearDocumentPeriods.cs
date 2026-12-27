// src/Ecr.Application/Documents/YearDocumentPeriods.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ LAND-YEAR L6: місяці року документа річної розкладки (<c>YearWithMonthColumns</c>) — вхід «річних режимів» читань
/// (Issues, журнал аркуша, журнал переходів, проблеми розрахунку): дані місяця m лежать у періоді m, а річний перегляд
/// відкрито на якорі.
/// </summary>
public static class YearDocumentPeriods
{
    /// <summary>
    /// Ключі календаря проєкту в році <paramref name="period"/> за зростанням, якщо документ — річної розкладки
    /// (<see cref="IMonthColumnRouter.RoutesComputedVersion"/>); інакше <c>null</c> (читання — як для одного періоду).
    /// </summary>
    /// <param name="router">Роутер місячних колонок; <c>null</c> (старі збирання) — <c>null</c>.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="period">Період перегляду (його рік задає місяці).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Документ і календар — з кешу роутера (scope); вимкнений роутер — без звернень до бази.</remarks>
    public static async Task<IReadOnlyList<int>?> ResolveAsync(
        IMonthColumnRouter? router, long documentId, PeriodKey period, CancellationToken ct)
    {
        if (router is not { Enabled: true } || !period.IsValid
            || await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not { } document
            || !router.RoutesComputedVersion(document.TemplateVersionId))
        {
            return null;
        }

        var months = await router.YearPeriodKeysAsync(document.ProjectId, period.Year, ct).ConfigureAwait(false);
        return months.Count == 0 ? null : months;
    }

    /// <summary>
    /// Чи документ у періоді <paramref name="period"/> має річну розкладку (без читання календаря) — для позначки місяця в
    /// рядках відповіді й поза річним режимом.
    /// </summary>
    /// <param name="router">Роутер місячних колонок.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="period">Період перегляду: розкладка — властивість версії ПЕРІОДУ (після переносу «з місяця» вона різна).</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<bool> IsYearLayoutAsync(
        IMonthColumnRouter? router, long documentId, PeriodKey period, CancellationToken ct)
        => router is { Enabled: true }
           && await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is { } document
           && router.RoutesComputedVersion(document.TemplateVersionId);

    /// <summary>
    /// Whether the numbers of the year stand on the page of the month: the version has the year layout and the project goes by months. The periods of any
    /// other project keep all their numbers themselves. The router remembers the answer; nothing is asked for another layout.
    /// </summary>
    /// <param name="router">Router; <c>null</c> - test factories.</param>
    /// <param name="templateVersionId">Version of the period.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<bool> HoldsYearAsync(
        IMonthColumnRouter? router, int templateVersionId, long documentId, int periodKey, CancellationToken ct)
        => router?.RoutesComputedVersion(templateVersionId) == true
           && await router.GetDocumentAsync(documentId, new PeriodKey(periodKey), ct).ConfigureAwait(false) is not null;
}
