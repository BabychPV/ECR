using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Expressions.Binding;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ no-hardcode PR3: <see cref="IMethodologySourceReadStore"/> над <c>cfg.FormulaDependency</c>.</summary>
/// <param name="db">Контекст бази.</param>
public sealed class MethodologySourceReadStore(EcrDbContext db) : IMethodologySourceReadStore
{
    /// <inheritdoc />
    public async Task<int> ReplaceAsync(int methodologyVersionId, IReadOnlyList<SourceTableRead> reads, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reads);

        var stale = await db.FormulaDependencies
            .Where(d => d.SourceKind == FormulaDependency.MethodologyVersionSource && d.MethodologyVersionId == methodologyVersionId)
            .ToListAsync(ct).ConfigureAwait(false);
        db.FormulaDependencies.RemoveRange(stale);

        var edges = new List<FormulaDependency>();
        SourceTableReads.Attach(edges, reads, (template, sortOrder) => FormulaDependency.ForMethodology(methodologyVersionId, template, sortOrder));
        var unbound = await SourceReadBinder.BindAsync(db, edges, ct).ConfigureAwait(false);
        var kept = edges.Except(unbound).ToList();
        await db.FormulaDependencies.AddRangeAsync(kept, ct).ConfigureAwait(false);
        return kept.Count;
    }
}
