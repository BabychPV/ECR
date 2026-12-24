// src/Ecr.Application/Ports/ICurrentResultFilterReader.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Narrowed reading of numbers of the current run: only the results that can reach the cells of the given tables
/// (Q-17, set-based reading of the API slice).
/// </summary>
/// <remarks>
/// ⛔ Це ЗВУЖЕННЯ <see cref="ICalculationResultStore.ReadCurrentAsync"/>, а не інше правило: ті самі прогони (власний
/// документний, інакше проєктний), те саме упорядкування, та сама стеля <c>MaxResults</c> (50 000) —
/// але лише для відфільтрованого набору й на КОЖЕН екземпляр таблиці окремо (файл читає всі таблиці одним запитом). Фільтр — НАДМНОЖИНА того, що вибирає накладення
/// (<c>CalculatedCellOverlay</c>): воно й надалі повторює точну умову (код виходу, версія, екземпляр) у пам'яті.
/// <para>
/// Окремий порт (а не новий член <see cref="ICalculationResultStore"/>): тест-подвійники старого порту не знають про
/// звуження, і накладення, не знайшовши цього порту в реалізації, читає повний набір, як до Q-17.
/// </para>
/// <para>
/// ⚠ Навіщо: на Land результатів документа за період — p50 1 440, p95 95 920, і майже всі належать ІНШИМ таблицям
/// документа (зріз однієї таблиці вичитував їх усі, сортував і переносив у памʼять; понад 50 000 — відмова 422).
/// </para>
/// </remarks>
public interface ICurrentResultFilterReader
{
    /// <summary>Числа актуального прогону документа за період, звужені до <paramref name="filter"/>.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="filter">Що саме може знадобитися накладенню.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Результати в порядку рядка й коду виходу, як у <see cref="ICalculationResultStore.ReadCurrentAsync"/>.</returns>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentMatchingAsync(
        long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct);
}

/// <summary>Narrowing of number reading: a result is needed only if it matches ALL three sets.</summary>
/// <param name="TableInstanceIds">
/// Slice table instances; a result without an instance (<c>TableInstanceId IS NULL</c>, before D-401) is always needed.
/// </param>
/// <param name="OutputCodes">Коди виходів прив'язок таблиць (порівняння без урахування регістру, як у накладенні).</param>
/// <param name="MethodologyVersionIds">Версії методологій прив'язок таблиць.</param>
public sealed record CurrentResultFilter(
    IReadOnlyCollection<long> TableInstanceIds,
    IReadOnlyCollection<string> OutputCodes,
    IReadOnlyCollection<int> MethodologyVersionIds);
