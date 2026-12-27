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

    /// <summary>Ids of the registries with these codes; in a recalculation job each code is read once per job.</summary>
    /// <param name="store">Registry store of the asking branch.</param>
    /// <param name="codes">Codes of registries.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Code to id, without regard to case; a code without a registry is left out.</returns>
    public static async Task<IReadOnlyDictionary<string, int>> RegistryIdsAsync(
        IRegistryStore store, IReadOnlyCollection<string> codes, CancellationToken ct)
        => CalculationJobCache.Current is { } job
            ? await job.RegistryIdsAsync(codes, store.FindDefinitionsAsync, ct).ConfigureAwait(false)
            : (await store.FindDefinitionsAsync(codes, ct).ConfigureAwait(false) ?? [])
                .GroupBy(d => d.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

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

    /// <summary>The conversions of the results of a methodology to the units of their columns; <c>null</c> - there are none.</summary>
    /// <param name="store">Binding store of the asking branch.</param>
    /// <param name="units">Unit catalogue of the asking branch.</param>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<Application.Calculations.OutputColumnUnits?> OutputUnitsAsync(
        ICalculationBindingStore store, IUnitCatalog units, int methodologyId, CancellationToken ct)
    {
        IReadOnlyList<OutputColumnUnit>? columns;
        if (CalculationJobCache.Current is { } job)
        {
            columns = await job
                .OutputColumnUnitsAsync(methodologyId, (ids, token) => store.ListOutputColumnUnitsAsync(ids, token), ct).ConfigureAwait(false);
        }
        else
        {
            var found = await store.ListOutputColumnUnitsAsync([methodologyId], ct).ConfigureAwait(false);
            columns = found is not null && found.TryGetValue(methodologyId, out var own) ? own : null;
        }

        return columns is { Count: > 0 }
            ? Application.Calculations.OutputColumnUnits.Of(columns, await units.GetAsync(ct).ConfigureAwait(false))
            : null;
    }
}
