// src/Ecr.Application/Ports/IDocumentHeaderStore.cs

using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Ports;

/// <summary>
/// Доступ до значень шапки документа (<c>doc.DocumentHeaderValue</c>).
/// </summary>
public interface IDocumentHeaderStore
{
    /// <summary>
    /// Сирі значення шапки документа: <c>HeaderFieldDefId</c> → значення.
    /// Поле без запису в результат не потрапляє (порожня шапка — нормальний
    /// стан щойно створеного документа).
    /// </summary>
    public Task<IReadOnlyDictionary<int, DocumentHeaderValueData>> GetValuesAsync(
        long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ B2 L0 (B-2, B-read): значення шапки документа, ключовані <c>HeaderFieldDefId</c> ВЕРСІЇ
    /// <paramref name="templateVersionId"/> (зіставлення за кодом поля) — для подання й перевірки періоду, що живе на
    /// іншій версії, ніж поля шапки (перенос «з місяця» переписує шапку на чинну версію для всіх періодів).
    /// </summary>
    /// <remarks>
    /// Поле, якого у версії немає (або воно там видалене логічно), у результат не потрапляє. Версія збігається з версією
    /// значень — результат той самий, що в <see cref="GetValuesAsync"/> (без видалених полів). <see cref="GetValuesAsync"/>
    /// лишається для екранів шапки самого документа.
    /// </remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="templateVersionId">Версія шаблону, у Id полів якої віддати значення (зазвичай — версія періоду).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<int, DocumentHeaderValueData>> GetValuesForVersionAsync(
        long documentId, int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Значення шапки як значення виразів, ключовані кодом поля — готові для
    /// <c>IEvaluationContext.GetHeader</c> (<c>HDR.Code</c>). Поле без
    /// значення в результат не потрапляє: відсутній ключ і порожнє значення —
    /// той самий <see cref="ExpressionValue.Null"/> для читача, тому окремо
    /// не розрізняються.
    /// </summary>
    public Task<IReadOnlyDictionary<string, ExpressionValue>> GetExpressionValuesAsync(
        long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ D-603/D-118 (пакетний запис): <see cref="GetExpressionValuesAsync"/> для багатьох документів. Кожен запитаний
    /// документ є в результаті (без значень — порожній словник, як і поштучно).
    /// </summary>
    /// <param name="documentIds">Документи.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, ExpressionValue>>> GetExpressionValuesManyAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var result = new Dictionary<long, IReadOnlyDictionary<string, ExpressionValue>>();
        foreach (var documentId in documentIds.Distinct())
        {
            result[documentId] = await GetExpressionValuesAsync(documentId, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Записує (створює або оновлює) значення полів шапки. Хто і коли —
    /// відповідальність викликача (аудит пишеться окремо, той самий поділ,
    /// що й у <c>ICellStore.ApplyAsync</c>/<c>IAuditWriter</c>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="values"><c>HeaderFieldDefId</c> → нове значення.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task SaveValuesAsync(
        long documentId,
        IReadOnlyDictionary<int, DocumentHeaderValueData> values,
        CancellationToken ct);
}
