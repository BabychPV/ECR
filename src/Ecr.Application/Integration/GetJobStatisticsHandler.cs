using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Errors;

namespace Ecr.Application.Integration;

/// <summary>
/// Статистика продуктивності фонових задач за вікно часу — вкладка «Statistics» екрана «Jobs».
/// </summary>
/// <remarks>
/// ⛔ Авторизація — та сама межа, що в переліку й лічильниках (<see cref="GetJobsSummaryHandler"/>): без <c>mine</c>
/// потрібне <c>System.ViewHealth</c> (відмова — <c>403</c>, не порожня статистика); з <c>mine=true</c> рахуються лише
/// ВЛАСНІ запуски, автор — з <c>ICurrentUser</c>. Назви документів і проєктів віддаються тим самим читачам, яким їх
/// уже віддає перелік задач (<c>JobSummary</c>), — нової видимості тут немає.
///
/// ⚠ Вікно обмежене (<see cref="MaxWindowDays"/>) і читання має стелю (<see cref="MaxRuns"/>): розрахунок іде в
/// пам'яті процесу, і запит «за рік» не має забирати її всю. Перевищення стелі — не відмова, а позначка
/// <c>Truncated</c>: числа показані й названі заниженими.
/// </remarks>
public sealed class GetJobStatisticsHandler(
    IJobRunHistoryReader history,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Найдовше вікно (і попереднє вікно), діб: календарний місяць із запасом на зсув поясу.</summary>
    public const int MaxWindowDays = 32;

    /// <summary>Скільки запусків читається на обидва вікна разом.</summary>
    public const int MaxRuns = 400_000;

    /// <summary>Повертає статистику.</summary>
    /// <param name="from">Початок вікна (включно).</param>
    /// <param name="to">Кінець вікна (не включно).</param>
    /// <param name="compareFrom">Початок попереднього вікна; його кінець — <paramref name="from"/>.</param>
    /// <param name="groupBy">Групування; <c>null</c> — за типом задачі.</param>
    /// <param name="mine">Лише власні запуски; не вимагає <c>System.ViewHealth</c>.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Анонім, або чужі запуски без права.</exception>
    /// <exception cref="BusinessRuleException">Вікно чи групування поза межами.</exception>
    public async Task<JobStatistics> HandleAsync(
        DateTimeOffset from, DateTimeOffset to, DateTimeOffset compareFrom, string? groupBy, bool mine,
        CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Потрібна автентифікація.",
                         new Dictionary<string, object?>
                         {
                             ["messageKey"] = "err.ECR-AUTH-0401.anonymous",
                         });

        if (!mine)
        {
            await ListTemplatesHandler
                .RequireAsync(access, currentUser, GetJobStatusHandler.Permission, ct)
                .ConfigureAwait(false);
        }

        var grouping = groupBy is { Length: > 0 } ? groupBy : JobStatisticsCalculator.ByType;

        if (!JobStatisticsCalculator.Groupings.Contains(grouping, StringComparer.Ordinal))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Групування «{grouping}» не існує; відомі: {string.Join(", ", JobStatisticsCalculator.Groupings)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.jobStatisticsGroupBy",
                    ["groupBy"] = grouping,
                });
        }

        var (fromUtc, toUtc, compareUtc) = (from.UtcDateTime, to.UtcDateTime, compareFrom.UtcDateTime);
        var limit = TimeSpan.FromDays(MaxWindowDays);

        if (fromUtc >= toUtc || compareUtc >= fromUtc || toUtc - fromUtc > limit || fromUtc - compareUtc > limit)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Вікно статистики має бути впорядкованим (compareFrom < from < to) і не довшим за {MaxWindowDays} діб.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.jobStatisticsWindow",
                    ["maxDays"] = MaxWindowDays,
                });
        }

        var author = mine ? userId : (int?)null;

        // ⚠ Поточне вікно читається першим і на всю стелю: якщо обрізати доведеться, то попереднє (порівняння),
        // а не те, заради якого екран відкрили.
        var current = await history.ReadAsync(fromUtc, toUtc, author, MaxRuns, ct).ConfigureAwait(false);
        var previous = await history
            .ReadAsync(compareUtc, fromUtc, author, Math.Max(1, MaxRuns - current.Runs.Count), ct)
            .ConfigureAwait(false);

        var statistics = JobStatisticsCalculator.Compute(
            current.Runs, previous.Runs, fromUtc, toUtc, compareUtc, grouping, current.Truncated || previous.Truncated);

        return await NamedAsync(statistics, ct).ConfigureAwait(false);
    }

    /// <summary>Дописує назви проєктів, документів і авторів — одним читанням на показані рядки.</summary>
    private async Task<JobStatistics> NamedAsync(JobStatistics statistics, CancellationToken ct)
    {
        var projects = statistics.Groups.Select(g => g.ProjectId)
            .Concat(statistics.Slowest.Select(s => s.ProjectId))
            .Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        var documents = statistics.Groups.Select(g => g.DocumentId)
            .Concat(statistics.Slowest.Select(s => s.DocumentId))
            .Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        var users = statistics.Groups.Select(g => g.UserId)
            .Concat(statistics.Slowest.Select(s => s.UserId))
            .Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();

        if (projects.Count == 0 && documents.Count == 0 && users.Count == 0)
        {
            return statistics;
        }

        var names = await history.ResolveNamesAsync(projects, documents, users, ct).ConfigureAwait(false);

        string? Project(int? id) => id is { } known ? names.ProjectCodes.GetValueOrDefault(known) : null;
        string? User(int? id) => id is { } known ? names.UserNames.GetValueOrDefault(known) : null;

        return statistics with
        {
            Groups = statistics.Groups
                .Select(g => g with
                {
                    ProjectCode = Project(g.ProjectId),
                    DocumentKey = g.DocumentId is { } d && names.Documents.TryGetValue(d, out var doc) ? doc.Key : null,
                    DocumentNameL10n =
                        g.DocumentId is { } n && names.Documents.TryGetValue(n, out var named) ? named.Name : null,
                    UserDisplayName = User(g.UserId),
                })
                .ToList(),
            Slowest = statistics.Slowest
                .Select(s => s with
                {
                    ProjectCode = Project(s.ProjectId),
                    DocumentKey = s.DocumentId is { } d && names.Documents.TryGetValue(d, out var doc) ? doc.Key : null,
                    DocumentNameL10n =
                        s.DocumentId is { } n && names.Documents.TryGetValue(n, out var named) ? named.Name : null,
                    CreatedByDisplayName = User(s.UserId),
                })
                .ToList(),
        };
    }
}
