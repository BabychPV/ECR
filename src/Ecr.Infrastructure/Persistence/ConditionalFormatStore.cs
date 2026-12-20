using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="IConditionalFormatStore"/> over <see cref="EcrDbContext"/>.</summary>
public sealed class ConditionalFormatStore(EcrDbContext db) : IConditionalFormatStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ConditionalFormatRule>> GetAsync(
        int templateVersionId, CancellationToken ct, string? tableCode = null)
        => await db.ConditionalFormatRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == templateVersionId)
            .Where(r => tableCode == null || r.TableCode == null || r.TableCode == tableCode)
            .OrderBy(r => r.ColumnCode).ThenBy(r => r.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task ReplaceAsync(
        int templateVersionId, IReadOnlyList<ConditionalFormatRule> rules, CancellationToken ct)
    {
        // One SaveChanges: EF orders DELETE before INSERT, so UQ_CondFmt_Order
        // does not interfere with the replacement (proved by ConditionalFormatStoreTests).
        var existing = await db.ConditionalFormatRules
            .Where(r => r.TemplateVersionId == templateVersionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        db.ConditionalFormatRules.RemoveRange(existing);
        db.ConditionalFormatRules.AddRange(rules);
    }
}