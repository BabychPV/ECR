using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IDocumentHeaderStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class DocumentHeaderStore(EcrDbContext db) : IDocumentHeaderStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, DocumentHeaderValueData>> GetValuesAsync(
        long documentId, CancellationToken ct)
    {
        var rows = await db.DocumentHeaderValues
            .AsNoTracking()
            .Where(v => v.DocumentId == documentId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(v => v.HeaderFieldDefId, v => v.ToData());
    }

    /// <inheritdoc />
    /// <remarks>
    /// Один запит: значення → поле значення (код) → поле версії <paramref name="templateVersionId"/> з тим самим кодом.
    /// ⚠ Два значення документа під одним кодом (рядки різних версій — перенос мав би їх звести) — перемагає значення поля
    /// САМОЇ версії, далі новіше поле (більший Id): результат детермінований.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, DocumentHeaderValueData>> GetValuesForVersionAsync(
        long documentId, int templateVersionId, CancellationToken ct)
    {
        var rows = await (
                from value in db.DocumentHeaderValues.AsNoTracking()
                join own in db.HeaderFieldDefs.AsNoTracking() on value.HeaderFieldDefId equals own.Id
                join target in db.HeaderFieldDefs.AsNoTracking() on own.Code equals target.Code
                where value.DocumentId == documentId
                      && target.TemplateVersionId == templateVersionId
                      && !target.IsDeleted
                select new { TargetId = target.Id, SameVersion = own.TemplateVersionId == templateVersionId, OwnId = own.Id, Value = value })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.TargetId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.SameVersion).ThenByDescending(r => r.OwnId).First().Value.ToData());
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Приєднання до <c>HeaderFieldDef</c> тут потрібне, щоб віддати
    /// значення, ключовані КОДОМ поля: рушій виразів (<c>HDR.Code</c>) знає
    /// код, а не внутрішній <c>HeaderFieldDefId</c>.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, ExpressionValue>> GetExpressionValuesAsync(
        long documentId, CancellationToken ct)
    {
        var rows = await (
            from value in db.DocumentHeaderValues.AsNoTracking()
            join field in db.HeaderFieldDefs.AsNoTracking() on value.HeaderFieldDefId equals field.Id
            where value.DocumentId == documentId && !field.IsDeleted
            select new { field.Code, Value = value })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new Dictionary<string, ExpressionValue>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            result[row.Code] = HeaderValueMapping.ToExpressionValue(row.Value.ToData());
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>✎ D-603/D-118: той самий запит, що й <see cref="GetExpressionValuesAsync"/>, — одним на всі документи.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, ExpressionValue>>> GetExpressionValuesManyAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().ToList();
        var result = ids.ToDictionary(
            id => id, _ => new Dictionary<string, ExpressionValue>(StringComparer.Ordinal));
        if (ids.Count == 0)
        {
            return new Dictionary<long, IReadOnlyDictionary<string, ExpressionValue>>();
        }

        var rows = await (
            from value in db.DocumentHeaderValues.AsNoTracking()
            join field in db.HeaderFieldDefs.AsNoTracking() on value.HeaderFieldDefId equals field.Id
            where ids.Contains(value.DocumentId) && !field.IsDeleted
            select new { value.DocumentId, field.Code, Value = value })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            result[row.DocumentId][row.Code] = HeaderValueMapping.ToExpressionValue(row.Value.ToData());
        }

        return result.ToDictionary(r => r.Key, IReadOnlyDictionary<string, ExpressionValue> (r) => r.Value);
    }

    /// <inheritdoc />
    public async Task SaveValuesAsync(
        long documentId,
        IReadOnlyDictionary<int, DocumentHeaderValueData> values,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);

        var fieldIds = values.Keys.ToArray();
        var existing = await db.DocumentHeaderValues
            .Where(v => v.DocumentId == documentId && fieldIds.Contains(v.HeaderFieldDefId))
            .ToDictionaryAsync(v => v.HeaderFieldDefId, ct)
            .ConfigureAwait(false);

        foreach (var (fieldId, data) in values)
        {
            if (existing.TryGetValue(fieldId, out var row))
            {
                row.Apply(data);
            }
            else
            {
                db.DocumentHeaderValues.Add(new DocumentHeaderValue(documentId, fieldId, data));
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
