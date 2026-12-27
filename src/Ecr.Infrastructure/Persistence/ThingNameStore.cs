// src/Ecr.Infrastructure/Persistence/ThingNameStore.cs
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IThingNameStore"/> over <see cref="EcrDbContext"/>: a seek by the primary key each.</summary>
public sealed class ThingNameStore(EcrDbContext db) : IThingNameStore
{
    /// <inheritdoc />
    public async Task<LocalizedText?> ProjectAsync(int projectId, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.NameL10n)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, string>> DocumentsAsync(
        IReadOnlyCollection<long> documentIds, int? projectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().Take(MessageNames.MaxListed).ToList();
        return await db.Documents.AsNoTracking()
            .Where(d => ids.Contains(d.Id) && (projectId == null || d.ProjectId == projectId))
            .OrderBy(d => d.Id)
            .Select(d => new { d.Id, d.BusinessKey })
            .Take(MessageNames.MaxListed)
            .ToDictionaryAsync(d => d.Id, d => d.BusinessKey, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PeriodKind?> PeriodKindAsync(int? projectId, long? documentId, CancellationToken ct)
        => await (projectId is { } project
                ? db.Projects.AsNoTracking().Where(p => p.Id == project)
                : from d in db.Documents.AsNoTracking()
                  where d.Id == documentId
                  join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                  select p)
            .Select(p => (PeriodKind?)p.PeriodKind)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<string?> SourceEntityAsync(int sourceEntityId, CancellationToken ct)
        => await db.SourceEntities.AsNoTracking()
            .Where(e => e.Id == sourceEntityId)
            .Select(e => e.DisplayName ?? e.Code)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<LocalizedText?> DataSourceAsync(int dataSourceId, CancellationToken ct)
        => await db.DataSources.AsNoTracking()
            .Where(s => s.Id == dataSourceId)
            .Select(s => s.NameL10n)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
}
