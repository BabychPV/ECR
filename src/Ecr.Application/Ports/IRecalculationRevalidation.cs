// src/Ecr.Application/Ports/IRecalculationRevalidation.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE (C2): після успішного перерахунку методологій — постановка тихої повторної перевірки перерахованих
/// місяців (окремою задачею <see cref="IRevalidateDocumentJob"/>, по одній на документ і місяць, поза орендою перерахунку).
/// </summary>
public interface IRecalculationRevalidation
{
    /// <summary>Ставить перевірку місяців, що вже мають збережену перевірку.</summary>
    /// <param name="periodsByDocument">Документи й місяці, які перерахував прогін.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки місяців поставлено.</returns>
    public Task<int> RevalidateAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct);
}

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE (огляд MED-4b): маркер задачі тихої повторної перевірки одного документа за місяць; ціль черги —
/// <see cref="RevalidateDocumentTarget.Of"/> (злиття: скільки б прогонів не завершилось, задача одна).
/// </summary>
public interface IRevalidateDocumentJob : IBackgroundJob;

/// <summary>Payload <see cref="IRevalidateDocumentJob"/>.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PeriodKey">Місяць.</param>
/// <param name="AskedAt">
/// When the check was asked for (UTC). It waits from then for the recalculations of the month; <c>null</c> - it does not wait.
/// </param>
public sealed record RevalidateDocumentRequest(long DocumentId, int PeriodKey, DateTime? AskedAt = null);

/// <summary>Ціль черги тихої повторної перевірки.</summary>
public static class RevalidateDocumentTarget
{
    /// <summary><c>doc{id}-p{місяць}-revalidate</c>.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць.</param>
    public static string Of(long documentId, int periodKey)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-p{periodKey}-revalidate");
}
