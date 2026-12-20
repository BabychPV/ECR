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
    /// Raw document header values: <c>HeaderFieldDefId</c> → value.
    /// A field without a record does not appear in the result (an empty header is a normal
    /// state of a just-created document).
    /// </summary>
    public Task<IReadOnlyDictionary<int, DocumentHeaderValueData>> GetValuesAsync(
        long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ B2 L0 (B-2, B-read): document header values keyed by <c>HeaderFieldDefId</c> of the VERSION
    /// <paramref name="templateVersionId"/> (matching by field code) — for submission and period checks that live on a
    /// different version than the header fields (a "from month" transfer rewrites the header to the current version for all periods).
    /// </summary>
    /// <remarks>
    /// A field that the version does not have (or that is logically deleted there) does not appear in the result. The version matches the values'
    /// version — the result is the same as in <see cref="GetValuesAsync"/> (without deleted fields). <see cref="GetValuesAsync"/>
    /// remains for the header screens of the document itself.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="templateVersionId">Template version whose field Ids the values are returned for (usually — the period's version).</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="documentId">Document.</param>
    /// <param name="values"><c>HeaderFieldDefId</c> → new value.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task SaveValuesAsync(
        long documentId,
        IReadOnlyDictionary<int, DocumentHeaderValueData> values,
        CancellationToken ct);
}
