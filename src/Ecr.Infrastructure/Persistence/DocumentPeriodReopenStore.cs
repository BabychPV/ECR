using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IDocumentPeriodReopenStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <param name="db">Контекст бази.</param>
/// <param name="windowDefaults">✎ project-window: системне типове зміщення вікна; <c>null</c> (тести) — 45.</param>
/// <param name="windowResolver">✎ project-window: резолвер вікна; <c>null</c> — вбудований.</param>
public sealed class DocumentPeriodReopenStore(
    EcrDbContext db,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null) : IDocumentPeriodReopenStore
{
    /// <summary>Правило ефективного стану — те саме, що в рішенні про запис (F-08).</summary>
    private static readonly PeriodStateCalculator PeriodStates = new();

    /// <inheritdoc />
    public async Task<DocumentPeriodFacts?> GetFactsAsync(
        long documentId, int periodKey, DateTime utcNow, CancellationToken ct)
    {
        // Один запит: документ → проєкт, період — підзапитом (як `PeriodStore.FindPeriodStateAsync`).
        var row = await (
                from document in db.Documents.AsNoTracking()
                where document.Id == documentId
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                select new
                {
                    project.Id,
                    project.Code,
                    project.Status,
                    project.IsArchiving,
                    // Версія ПЕРІОДУ (шкала версій проєкту), а не чинна: журнал описує зміну саме цього місяця.
                    // ✎ B74 P2: шкала шаблону документа напряму; NULL TemplateId — основний шаблон (як досі).
                    TemplateVersionId = document.TemplateId == null
                        ? EcrDbContext.VersionOf(document.ProjectId, periodKey)
                        : EcrDbContext.TemplateVersionOf(document.ProjectId, document.TemplateId.Value, periodKey),
                    project.TimeZoneId,
                    project.PeriodStart,
                    project.PeriodEnd,
                    project.WindowOffsetDays,
                    document.BusinessKey,
                    Period = db.Periods
                        .AsNoTracking()
                        .Where(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey)
                        .FirstOrDefault(),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        // ⚠ Ефективний стан лише для АКТИВНОГО проєкту — як у рішенні про запис (`A7-25`).
        PeriodState? state = row.Period is null
            ? null
            : row.Status == ProjectStatus.Active
                ? PeriodStates.Effective(
                    row.Period,
                    utcNow,
                    (await windowResolver.ResolveAsync(
                            windowDefaults,
                            new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId),
                            ct)
                        .ConfigureAwait(false)).Grace)
                : row.Period.State;

        return new DocumentPeriodFacts(
            row.Id, row.Code, row.Status, row.TemplateVersionId, row.TimeZoneId, row.BusinessKey, state, row.IsArchiving);
    }

    /// <inheritdoc />
    public Task<DocumentPeriodReopen?> FindOpenAsync(long documentId, int periodKey, CancellationToken ct)
        => db.DocumentPeriodReopens
            .FirstOrDefaultAsync(x => x.DocumentId == documentId && x.PeriodKeyValue == periodKey && x.ClosedAt == null, ct);

    /// <inheritdoc />
    public Task<DocumentPeriodReopenView?> FindActiveViewAsync(
        long documentId, int periodKey, DateTime utcNow, CancellationToken ct)
        => (from x in db.DocumentPeriodReopens.AsNoTracking()
            where x.DocumentId == documentId
                  && x.PeriodKeyValue == periodKey
                  && x.ClosedAt == null
                  && x.OpenUntil > utcNow
            join u in db.Users.AsNoTracking() on x.OpenedByUserId equals u.Id into users
            from u in users.DefaultIfEmpty()
            select new DocumentPeriodReopenView(
                x.Id, x.PeriodKeyValue, x.OpenUntil, x.Reason, x.OpenedByUserId, u == null ? null : u.DisplayName, x.OpenedAt))
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public void Add(DocumentPeriodReopen exception) => db.DocumentPeriodReopens.Add(exception);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectDocumentReopenItem>> ListActiveForProjectAsync(
        int projectId, DateTime utcNow, CancellationToken ct)
        => await (from x in db.DocumentPeriodReopens.AsNoTracking()
                  where x.ClosedAt == null && x.OpenUntil > utcNow
                  join d in db.Documents.AsNoTracking() on x.DocumentId equals d.Id
                  where d.ProjectId == projectId
                  join u in db.Users.AsNoTracking() on x.OpenedByUserId equals u.Id into users
                  from u in users.DefaultIfEmpty()
                  orderby x.PeriodKeyValue, d.BusinessKey
                  select new ProjectDocumentReopenItem(
                      x.Id, x.DocumentId, d.BusinessKey, x.PeriodKeyValue, x.OpenUntil, x.Reason,
                      u == null ? null : u.DisplayName))
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
