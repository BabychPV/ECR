// src/Ecr.Application/Ports/IRecalculationRevalidation.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE (C2): тиха повторна перевірка перерахованих місяців після успішного перерахунку методологій.
/// </summary>
public interface IRecalculationRevalidation
{
    /// <summary>Перевіряє знову місяці, що мають збережену перевірку.</summary>
    /// <param name="periodsByDocument">Документи й місяці, які перерахував прогін.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки місяців перевірено.</returns>
    public Task<int> RevalidateAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct);
}
