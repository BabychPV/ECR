using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Читання <c>itg.JobRunHistory</c> для статистики продуктивності.</summary>
/// <remarks>
/// ⚠ Вікно — діапазон кластерного індексу <c>(FinishedAt, Id)</c>: послідовне читання без сортування.
///
/// ⚠ Рядки йдуть потоком, а коди задач і стани інтернуються: у вікні — сотні тисяч рядків і десяток різних
/// кодів; без цього кожен рядок ніс би власну копію 60-символьного імені типу.
/// </remarks>
public sealed class JobRunHistoryReader(EcrDbContext db) : IJobRunHistoryReader
{
    /// <inheritdoc />
    public async Task<JobRunWindow> ReadAsync(
        DateTime fromUtc, DateTime toUtc, int? createdByUserId, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);

        var query = db.JobRunHistory.AsNoTracking().Where(h => h.FinishedAt >= fromUtc && h.FinishedAt < toUtc);

        // ⛔ Автор — КОН'ЮНКЦІЯ, як у переліку й лічильниках: «мої» не стає «мої або чужі».
        if (createdByUserId is { } author)
        {
            query = query.Where(h => h.CreatedByUserId == author);
        }

        var rows = query
            .OrderByDescending(h => h.FinishedAt)
            .ThenByDescending(h => h.Id)
            .Take(maxRows + 1)
            .Select(h => new
            {
                h.JobId,
                h.JobCode,
                h.State,
                h.StartedAt,
                h.FinishedAt,
                h.CreatedAt,
                h.Attempt,
                h.CreatedByUserId,
                h.DocumentId,
                h.TargetKey,
                DocumentProjectId = db.Documents
                    .Where(d => d.Id == h.DocumentId)
                    .Select(d => (int?)d.ProjectId)
                    .FirstOrDefault(),
            })
            .AsAsyncEnumerable();

        var interned = new Dictionary<string, string>(StringComparer.Ordinal);
        var runs = new List<JobRun>();
        var truncated = false;

        await foreach (var row in rows.WithCancellation(ct).ConfigureAwait(false))
        {
            if (runs.Count == maxRows)
            {
                truncated = true;
                break;
            }

            // Проєкт: документа, інакше — з цілі перерахунку проєкту (черга пише її в `TargetKey`, Quartz — на
            // початок `JobId`), як у переліку задач.
            var projectId = row.DocumentProjectId
                            ?? JobListKinds.ProjectIdOfTarget(row.TargetKey)
                            ?? JobListKinds.ProjectIdOfTarget(row.JobId);

            runs.Add(new JobRun(
                row.JobId, Intern(interned, row.JobCode), Intern(interned, row.State), row.StartedAt, row.FinishedAt,
                row.CreatedAt, row.Attempt, row.CreatedByUserId, row.DocumentId, projectId));
        }

        return new JobRunWindow(runs, truncated);
    }

    /// <inheritdoc />
    public async Task<JobRunNames> ResolveNamesAsync(
        IReadOnlyCollection<int> projectIds, IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int> userIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        ArgumentNullException.ThrowIfNull(documentIds);
        ArgumentNullException.ThrowIfNull(userIds);

        var projects = projectIds.Count == 0
            ? new Dictionary<int, string>()
            : await db.Projects
                .AsNoTracking()
                .Where(p => projectIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Code })
                .ToDictionaryAsync(p => p.Id, p => p.Code, ct)
                .ConfigureAwait(false);

        var documents = new Dictionary<long, (string Key, LocalizedText? Name)>();

        if (documentIds.Count > 0)
        {
            var found = await db.Documents
                .AsNoTracking()
                .Where(d => documentIds.Contains(d.Id))
                .Select(d => new { d.Id, d.BusinessKey, d.NameL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var document in found)
            {
                documents[document.Id] = (document.BusinessKey, document.NameL10n);
            }
        }

        var users = userIds.Count == 0
            ? new Dictionary<int, string>()
            : await db.Users
                .AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .Select(u => new { u.Id, u.DisplayName })
                .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct)
                .ConfigureAwait(false);

        return new JobRunNames(projects, documents, users);
    }

    private static string Intern(Dictionary<string, string> pool, string value)
    {
        if (pool.TryGetValue(value, out var known))
        {
            return known;
        }

        pool[value] = value;

        return value;
    }
}
