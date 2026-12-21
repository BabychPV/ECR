// src/Ecr.Application/Ports/IDocumentHeaderStore.cs

using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Ports;

/// <summary>
/// Access to document header values (<c>doc.DocumentHeaderValue</c>).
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
    /// ✎ B2 L0 (B-2, B-read): document header values keyed by <c>HeaderFieldDefId</c> of the VERSION
    /// <paramref name="templateVersionId"/> (matching by field code) — for submission and period checks that live on a
    /// different version than the header fields (a "from month" transfer rewrites the header to the current version for all periods).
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
    /// Header values as expression values, keyed by field code — ready for
    /// <c>IEvaluationContext.GetHeader</c> (<c>HDR.Code</c>). A field without a
    /// value does not appear in the result: a missing key and an empty value are
    /// the same <see cref="ExpressionValue.Null"/> for the reader, so they are not
    /// distinguished.
    /// </summary>
    public Task<IReadOnlyDictionary<string, ExpressionValue>> GetExpressionValuesAsync(
        long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ D-603/D-118 (batch write): <see cref="GetExpressionValuesAsync"/> for many documents. Every requested
    /// document is in the result (without values — an empty dictionary, as with one-by-one calls).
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
    /// Writes (creates or updates) header field values. Who and when is
    /// the caller's responsibility (audit is written separately, the same split
    /// as in <c>ICellStore.ApplyAsync</c>/<c>IAuditWriter</c>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="values"><c>HeaderFieldDefId</c> → нове значення.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task SaveValuesAsync(
        long documentId,
        IReadOnlyDictionary<int, DocumentHeaderValueData> values,
        CancellationToken ct);
}
