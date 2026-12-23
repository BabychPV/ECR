// src/Ecr.Application/Registries/SourceDocumentEmptyMonths.cs
namespace Ecr.Application.Registries;

/// <summary>Місяць потоку HSE400 без складу газу: введено хоч щось, і ВСЕ введене — нуль.</summary>
/// <param name="Year">Рік документа.</param>
/// <param name="Month">Місяць, 1..12.</param>
/// <param name="Stream">Префікс потоку (<c>FG_Internal</c>).</param>
public readonly record struct SourceDocumentEmptyMonth(int Year, int Month, string Stream);

/// <summary>
/// land-gas-silent-zero (R3): місяці потоків HSE400, де склад «введено нулями», тобто складу насправді немає.
/// </summary>
/// <remarks>
/// <para>
/// Сума часток газу не буває нулем, тож місяць з усіма нулями — не склад. Методологія HSE400 при цьому дає ПРАВДОПОДІБНІ
/// числа (чистий азот: густина 1,1652, теплота згоряння 0), і Land рахує нулі або хибні ненульові викиди без проблеми.
/// </para>
/// <para>
/// ⛔ Ознака — місяць потоку цілком, а не нуль окремого показника: окремий 0 законний (LPG_HMB без H2S; викид, округлений
/// до 0 на 12 знаках). Порожній місяць (нічого не введено) сюди не входить: там <c>#N/A</c> → MissingInputs уже є.
/// Те саме правило, що «нульовий місяць → F_ = 0» у <c>SourceDocumentCompositionReader</c>; значень не змінює.
/// </para>
/// </remarks>
public static class SourceDocumentEmptyMonths
{
    /// <summary>Знаходить місяці потоків, де весь введений склад — нулі.</summary>
    /// <param name="cells">Непорожні числові комірки документа; розрахункові рядки (<see cref="SourceDocumentCell.IsCalculated"/>) не враховуються.</param>
    /// <returns>За роком, місяцем і потоком; потік — у написанні першої комірки.</returns>
    public static IReadOnlyList<SourceDocumentEmptyMonth> Find(IEnumerable<SourceDocumentCell> cells)
    {
        ArgumentNullException.ThrowIfNull(cells);

        return
        [
            .. cells
                .Where(c => c.Month is >= 1 and <= 12 && !c.IsCalculated)
                .GroupBy(c => (c.Year, c.Month, Stream: c.Stream.ToUpperInvariant()))
                .Where(g => g.All(c => c.Value == 0m))
                .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month).ThenBy(g => g.Key.Stream, StringComparer.Ordinal)
                .Select(g => new SourceDocumentEmptyMonth(g.Key.Year, g.Key.Month, g.First().Stream)),
        ];
    }
}
