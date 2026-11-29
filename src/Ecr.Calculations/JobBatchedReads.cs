using Ecr.Application.Ports;

namespace Ecr.Calculations;

/// <summary>
/// ✎ DESIGN-calc-speedup P1: метадані прив'язок, що не залежать ні від документа, ні від періоду, — у задачі перерахунку
/// одним пакетним запитом на всі методології задачі (<see cref="CalculationJobCache"/>), поза задачею — як до кроку.
/// </summary>
/// <remarks>
/// ⛔ Замір копії (§3.3): <c>ListLookupRegistryIdsAsync</c> на кожну прив'язку × період — 87 викликів, 41 % SQL-часу фази
/// методологій; <c>ListOutputScalesAsync</c> — 183 виклики, 31 % логічних читань. Семантику не звужено: пакетне читання
/// дає для кожної методології рівно те, що поодинокий виклик (<c>CalculationBindingStoreBatchTests</c>).
/// </remarks>
internal static class JobBatchedReads
{
    /// <summary>Довідники lookup-колонок прив'язок методології.</summary>
    /// <param name="store">Сховище прив'язок гілки, яка питає.</param>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<IReadOnlyList<int>> LookupRegistryIdsAsync(
        ICalculationBindingStore store, int methodologyId, CancellationToken ct)
        => CalculationJobCache.Current is { } job
            ? await job.LookupRegistryIdsAsync(methodologyId, (ids, token) => store.ListLookupRegistryIdsForMethodologiesAsync(ids, token), ct)
                .ConfigureAwait(false)
            : await store.ListLookupRegistryIdsAsync(methodologyId, ct).ConfigureAwait(false) ?? [];

    /// <summary>Масштаби колонок-приймачів виходів методології; <c>null</c> лише від підставного сховища поза задачею.</summary>
    /// <param name="store">Сховище прив'язок гілки, яка питає.</param>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<IReadOnlyDictionary<string, byte?>?> OutputScalesAsync(
        ICalculationBindingStore store, int methodologyId, CancellationToken ct)
        => CalculationJobCache.Current is { } job
            ? await job.OutputScalesAsync(methodologyId, (ids, token) => store.ListOutputScalesForMethodologiesAsync(ids, token), ct)
                .ConfigureAwait(false)
            : await store.ListOutputScalesAsync(methodologyId, ct).ConfigureAwait(false);
}
