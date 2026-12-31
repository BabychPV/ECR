// src/Ecr.Infrastructure/Persistence/OwnerStandInQuery.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IOwnerStandInQuery"/> over EF Core.</summary>
public sealed class OwnerStandInQuery(EcrDbContext db, IClock clock) : IOwnerStandInQuery
{
    /// <inheritdoc />
    public async Task<StandInProject?> FindProjectAsync(int projectId, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new StandInProject(p.Id, p.Code, p.DocumentAccessMode, p.Status, p.IsArchiving, p.TimeZoneId))
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<StandInParties?> FindPartiesAsync(int id, CancellationToken ct)
        => await db.OwnerStandIns.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => new StandInParties(s.ProjectId, s.OwnerUserId, s.StandInUserId))
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>Two statements for any number of rows: the rows with the names, and the chosen documents of all of them.</remarks>
    public async Task<IReadOnlyList<OwnerStandInRow>> ListAsync(OwnerStandInFilter filter, int take, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var dayBefore = DateOnly.FromDateTime(clock.UtcNow).AddDays(-1);
        var entries = db.OwnerStandIns.AsNoTracking();
        if (filter.Id is { } id)
        {
            entries = entries.Where(s => s.Id == id);
        }

        if (filter.ProjectId is { } projectId)
        {
            entries = entries.Where(s => s.ProjectId == projectId);
        }

        if (filter.OwnerUserId is { } ownerId)
        {
            entries = entries.Where(s => s.OwnerUserId == ownerId);
        }

        if (filter.StandInUserId is { } standInId)
        {
            entries = entries.Where(s => s.StandInUserId == standInId);
        }

        if (filter.NotOver)
        {
            entries = entries.Where(s => s.EndedAt == null && s.LastDay >= dayBefore);
        }

        var rows = await (from s in entries
                          join p in db.Projects.AsNoTracking() on s.ProjectId equals p.Id
                          join o in db.Users.AsNoTracking() on s.OwnerUserId equals o.Id
                          join u in db.Users.AsNoTracking() on s.StandInUserId equals u.Id
                          orderby s.EndedAt == null && s.LastDay >= dayBefore ? 0 : 1, s.FirstDay descending, s.Id descending
                          select new
                          {
                              Entry = s,
                              Project = new StandInProject(p.Id, p.Code, p.DocumentAccessMode, p.Status, p.IsArchiving, p.TimeZoneId),
                              Owner = o.DisplayName,
                              Documents = db.Documents.Count(d => d.ProjectId == s.ProjectId && d.CreatedByUserId == s.OwnerUserId),
                              Person = u.DisplayName,
                              u.IsActive,
                              By = db.Users.Where(x => x.Id == s.CreatedByUserId).Select(x => x.DisplayName).FirstOrDefault(),
                              EndedBy = db.Users.Where(x => x.Id == s.EndedByUserId).Select(x => x.DisplayName).FirstOrDefault(),
                          })
            .Take(take)
            .ToListAsync(ct).ConfigureAwait(false);

        var chosen = rows.FindAll(r => !r.Entry.AllDocuments).ConvertAll(r => r.Entry.Id);
        var documents = chosen.Count == 0
            ? []
            : (await (from c in db.OwnerStandInDocuments.AsNoTracking()
                      join s in db.OwnerStandIns.AsNoTracking() on c.StandInId equals s.Id
                      join d in db.Documents.AsNoTracking() on c.DocumentId equals d.Id
                      where chosen.Contains(c.StandInId) && d.CreatedByUserId == s.OwnerUserId && d.ProjectId == s.ProjectId
                      orderby d.BusinessKey, d.Id
                      select new { c.StandInId, Row = new StandInDocumentRow(d.Id, d.BusinessKey) })
                .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(d => d.StandInId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<StandInDocumentRow>)[.. g.Select(d => d.Row)]);

        return
        [
            .. rows.Select(r => new OwnerStandInRow
            {
                Id = r.Entry.Id,
                Project = r.Project,
                OwnerUserId = r.Entry.OwnerUserId,
                OwnerDisplayName = r.Owner,
                OwnerDocumentCount = r.Documents,
                StandInUserId = r.Entry.StandInUserId,
                StandInDisplayName = r.Person,
                StandInIsActive = r.IsActive,
                FirstDay = r.Entry.FirstDay,
                LastDay = r.Entry.LastDay,
                AllDocuments = r.Entry.AllDocuments,
                Documents = documents.GetValueOrDefault(r.Entry.Id) ?? [],
                MayApprove = r.Entry.MayApprove,
                CreatedByDisplayName = r.By,
                EndedAt = r.Entry.EndedAt,
                EndedByDisplayName = r.EndedBy,
                RowVersion = r.Entry.RowVersion,
            }),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StandInOwnerRow>> ListOwnersAsync(int projectId, int? ownerUserId, CancellationToken ct)
        => await (from owned in db.Documents.AsNoTracking()
                      .Where(d => d.ProjectId == projectId && (ownerUserId == null || d.CreatedByUserId == ownerUserId))
                      .GroupBy(d => d.CreatedByUserId)
                      .Select(g => new { OwnerId = g.Key, Count = g.Count() })
                  join u in db.Users.AsNoTracking() on owned.OwnerId equals u.Id
                  orderby u.DisplayName, u.Id
                  select new StandInOwnerRow(u.Id, u.DisplayName, owned.Count))
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StandInOwnProject>> ListOwnProjectsAsync(int userId, CancellationToken ct)
        => await (from owned in db.Documents.AsNoTracking()
                      .Where(d => d.CreatedByUserId == userId)
                      .GroupBy(d => d.ProjectId)
                      .Select(g => new { ProjectId = g.Key, Count = g.Count() })
                  join p in db.Projects.AsNoTracking() on owned.ProjectId equals p.Id
                  where p.DocumentAccessMode == DocumentAccessMode.OwnerScoped
                  orderby p.Code, p.Id
                  select new StandInOwnProject(
                      new StandInProject(p.Id, p.Code, p.DocumentAccessMode, p.Status, p.IsArchiving, p.TimeZoneId), owned.Count))
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int> CountOwnedAsync(int projectId, int ownerUserId, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.ToArray();
        return ids.Length == 0
            ? 0
            : await db.Documents.AsNoTracking()
                .CountAsync(d => ids.Contains(d.Id) && d.ProjectId == projectId && d.CreatedByUserId == ownerUserId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StandInTime>> ListTimesAsync(
        IReadOnlyCollection<int> userIds, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        ArgumentNullException.ThrowIfNull(documentIds);

        var users = userIds.ToArray();
        var documents = documentIds.ToArray();
        return users.Length == 0 || documents.Length == 0
            ? []
            : await (from s in db.OwnerStandIns.AsNoTracking()
                     where users.Contains(s.StandInUserId)
                     join d in db.Documents.AsNoTracking() on new { s.ProjectId, OwnerUserId = s.OwnerUserId }
                         equals new { d.ProjectId, OwnerUserId = d.CreatedByUserId }
                     where documents.Contains(d.Id)
                           && (s.AllDocuments || db.OwnerStandInDocuments.Any(c => c.StandInId == s.Id && c.DocumentId == d.Id))
                     join p in db.Projects.AsNoTracking() on s.ProjectId equals p.Id
                     join o in db.Users.AsNoTracking() on s.OwnerUserId equals o.Id
                     orderby s.Id
                     select new StandInTime(
                         d.Id, s.StandInUserId, o.DisplayName, s.FirstDay, s.LastDay, s.CreatedAt, s.EndedAt, p.TimeZoneId))
                .ToListAsync(ct).ConfigureAwait(false);
    }
}
