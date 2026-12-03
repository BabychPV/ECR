using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Реалізація <see cref="IProjectVersionTimeline"/>: малий відсортований список рядків шкали на пару (проєкт, шаблон) у
/// спільному <see cref="IMemoryCache"/> (короткий строк + явне скидання), чиста функція — <see cref="ProjectVersionTimeline.VersionOf"/>.
/// </summary>
/// <remarks>
/// ⚠ Скидання (<see cref="Invalidate"/>) локальне для процесу; інший вузол побачить нову шкалу за <see cref="Lifetime"/>.
/// Тому писарі беруть <see cref="VersionOfFreshAsync"/>, а не кеш.
/// ✎ Єдине місце (разом із <c>doc.fn_TemplateVersionOf</c>/<c>doc.fn_VersionOf</c>), де читається
/// <c>Project.TemplateVersionId</c> для відповіді «яка версія».
/// ✎ B2 L0 (A-1): правило — рівно <c>doc.fn_TemplateVersionOf</c> (паритет доводить тест): рядки шкали ПАРИ, найбільший
/// початок ≤ періоду, раніше першого рядка — перший рядок; без шкали — <c>ProjectTemplate.CurrentTemplateVersionId</c> пари,
/// далі <c>Project.TemplateVersionId</c>, якщо вона цього шаблону. <c>templateId = null</c> — основний шаблон проєкту.
/// Ключ кешу — <c>ptl:{проєкт}:{шаблон або 0}</c>; усі записи проєкту залежать від одного «покоління»
/// (<see cref="CancellationTokenSource"/> під ключем <c>ptl:{проєкт}</c>), тож <see cref="Invalidate"/> скидає всі шаблони
/// проєкту разом. Покоління береться ДО читання бази: скидання посеред читання робить свіжо записаний знімок одразу
/// простроченим, а не живим на <see cref="Lifetime"/>.
/// </remarks>
public sealed class ProjectVersionTimelineService(IMemoryCache cache, EcrDbContext db) : IProjectVersionTimeline
{
    /// <summary>Строк життя запису кешу.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    /// <summary>Створення покоління проєкту — атомарне (кеш спільний для всіх областей DI).</summary>
    private static readonly Lock GenerationGate = new();

    private sealed record Snapshot(IReadOnlyList<TimelineEntry> Entries, int? Current);

    private static string Key(int projectId, int? templateId) => $"ptl:{projectId}:{templateId ?? 0}";

    private static string GenerationKey(int projectId) => $"ptl:{projectId}";

    /// <inheritdoc />
    public async Task<int> VersionOfAsync(int projectId, int? templateId, int periodKey, CancellationToken ct)
    {
        var snapshot = await LoadAsync(projectId, templateId, useCache: true, ct).ConfigureAwait(false);
        return ProjectVersionTimeline.VersionOf(snapshot.Entries, periodKey, snapshot.Current ?? 0);
    }

    /// <inheritdoc />
    public async Task<int> VersionOfFreshAsync(int projectId, int? templateId, int periodKey, CancellationToken ct)
    {
        var snapshot = await LoadAsync(projectId, templateId, useCache: false, ct).ConfigureAwait(false);
        return ProjectVersionTimeline.VersionOf(snapshot.Entries, periodKey, snapshot.Current ?? 0);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TimelineEntry>> GetAsync(int projectId, int? templateId, CancellationToken ct)
        => (await LoadAsync(projectId, templateId, useCache: true, ct).ConfigureAwait(false)).Entries;

    /// <inheritdoc />
    public async Task<int?> CurrentVersionAsync(int projectId, int? templateId, CancellationToken ct)
        => (await LoadAsync(projectId, templateId, useCache: false, ct).ConfigureAwait(false)).Current;

    /// <inheritdoc />
    public void Invalidate(int projectId)
    {
        CancellationTokenSource? generation;
        lock (GenerationGate)
        {
            if (!cache.TryGetValue(GenerationKey(projectId), out generation) || generation is null)
            {
                return;
            }

            cache.Remove(GenerationKey(projectId));
        }

        // ⚠ Не Dispose: токен покоління міг щойно взяти паралельний читач (запис кешу з ним одразу простроченим).
        generation.Cancel();
    }

    private CancellationTokenSource Generation(int projectId)
    {
        lock (GenerationGate)
        {
            if (cache.TryGetValue(GenerationKey(projectId), out CancellationTokenSource? existing) && existing is not null)
            {
                return existing;
            }

            var created = new CancellationTokenSource();
            cache.Set(GenerationKey(projectId), created, new MemoryCacheEntryOptions { Priority = CacheItemPriority.NeverRemove });
            return created;
        }
    }

    private async Task<Snapshot> LoadAsync(int projectId, int? templateId, bool useCache, CancellationToken ct)
    {
        var key = Key(projectId, templateId);
        if (useCache && cache.TryGetValue(key, out Snapshot? hit) && hit is not null)
        {
            return hit;
        }

        var generation = Generation(projectId).Token;

        // Шапка проєкту: чинна версія основного шаблону, її шаблон і чинна версія ПАРИ — одним запитом
        // (поле проєкту читається рівно раз: сторожі B74 рахують читання).
        var head = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.TemplateVersionId)
            .Select(main => new
            {
                TemplateVersionId = main,
                MainTemplateId = db.TemplateVersions
                    .Where(v => v.Id == main)
                    .Select(v => (int?)v.TemplateId)
                    .FirstOrDefault(),
                PairCurrent = db.ProjectTemplates
                    .Where(pt => pt.ProjectId == projectId
                                 && pt.TemplateId == (templateId ?? db.TemplateVersions
                                     .Where(v => v.Id == main)
                                     .Select(v => v.TemplateId)
                                     .FirstOrDefault()))
                    .Select(pt => (int?)pt.CurrentTemplateVersionId)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        Snapshot snapshot;
        if (head is null)
        {
            snapshot = new Snapshot([], null);
        }
        else
        {
            var template = templateId ?? head.MainTemplateId;
            var entries = await db.ProjectTemplateVersions
                .AsNoTracking()
                .Where(t => t.ProjectId == projectId && t.TemplateId == template)
                .OrderBy(t => t.FromPeriodKey)
                .Select(t => new TimelineEntry(t.FromPeriodKey, t.TemplateVersionId))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var current = head.PairCurrent
                          ?? (head.MainTemplateId == template ? head.TemplateVersionId : null);
            snapshot = new Snapshot(entries, current);
        }

        cache.Set(key, snapshot, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Lifetime,
            ExpirationTokens = { new CancellationChangeToken(generation) },
        });
        return snapshot;
    }
}
