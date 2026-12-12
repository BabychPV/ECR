// src/Ecr.Infrastructure/Persistence/SourceDryRunStore.cs
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ integ-pi-source-wizard lane 4: довідки пробного читання з бази ECR (лише читання).</summary>
public sealed class SourceDryRunStore(EcrDbContext db) : ISourceDryRunStore
{
    /// <inheritdoc />
    public async Task<string?> ProjectTimeZoneAsync(int projectId, CancellationToken ct)
    {
        var zones = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.TimeZoneId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return zones.Count == 0 ? null : zones[0];
    }

    /// <inheritdoc />
    public async Task<string?> EntityTimeZoneAsync(int sourceEntityId, CancellationToken ct)
    {
        var zones = await (
                from m in db.SourceEventMaps.AsNoTracking()
                join d in db.Documents.AsNoTracking() on m.DocumentId equals d.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where m.SourceEntityId == sourceEntityId && m.IsActive
                orderby m.Id
                select p.TimeZoneId)
            .Take(1)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return zones.Count == 0 ? null : zones[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> RegistryKeysAsync(int registryDefId, CancellationToken ct)
    {
        var entries = await db.RegistryEntries.AsNoTracking()
            .Where(e => e.RegistryDefId == registryDefId && e.IsActive && !e.IsDeleted)
            .Select(e => new { e.Code, e.DisplayL10n })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. entries
            .SelectMany(e => e.DisplayL10n.Values.Values.Prepend(e.Code))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}
