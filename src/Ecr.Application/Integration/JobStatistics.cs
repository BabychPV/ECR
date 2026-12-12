using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Integration;

/// <summary>Статистика продуктивності фонових задач за вікно часу (екран «Jobs», вкладка «Statistics»).</summary>
/// <param name="From">Початок вікна, UTC (включно).</param>
/// <param name="To">Кінець вікна, UTC (не включно).</param>
/// <param name="CompareFrom">Початок попереднього вікна, UTC; його кінець — <paramref name="From"/>.</param>
/// <param name="GroupBy">Групування: <c>type</c>, <c>project</c>, <c>document</c> або <c>author</c>.</param>
/// <param name="Truncated">Запусків більше, ніж стеля читання: числа занижені (найстаріші не враховані).</param>
/// <param name="Totals">Підсумок вікна.</param>
/// <param name="Previous">Підсумок попереднього вікна.</param>
/// <param name="Groups">Групи за сумарним часом (найбільші першими), до <see cref="JobStatisticsCalculator.MaxGroups"/>.</param>
/// <param name="GroupCount">Скільки груп у вікні всього.</param>
/// <param name="Slowest">Найдовші запуски вікна.</param>
/// <param name="Hours">Погодинне навантаження, UTC; лише години, де щось було.</param>
public sealed record JobStatistics(
    DateTime From, DateTime To, DateTime CompareFrom, string GroupBy, bool Truncated,
    JobStatisticsTotals Totals, JobStatisticsTotals Previous,
    IReadOnlyList<JobStatisticsGroup> Groups, int GroupCount,
    IReadOnlyList<JobStatisticsSlowRun> Slowest, IReadOnlyList<JobStatisticsHour> Hours);

/// <summary>Підсумок вікна.</summary>
/// <param name="Runs">Скільки запусків завершилось.</param>
/// <param name="TotalMs">Сумарний час виконання, мс.</param>
/// <param name="MedianMs">Медіана тривалості, мс; <c>null</c> — запусків немає.</param>
/// <param name="P95Ms">95-й перцентиль тривалості, мс; <c>null</c> — запусків немає.</param>
/// <param name="MaxMs">Найдовший запуск, мс; <c>null</c> — запусків немає.</param>
/// <param name="AvgWaitMs">
/// Середнє очікування в черзі (постановка → старт, перша спроба), мс; <c>null</c> — таких запусків немає.
/// </param>
/// <param name="Failed">Скільки завершилось провалом.</param>
/// <param name="FailedMs">Час, витрачений на провалені запуски, мс.</param>
/// <param name="Cancelled">Скільки скасовано під час виконання.</param>
public sealed record JobStatisticsTotals(
    int Runs, long TotalMs, long? MedianMs, long? P95Ms, long? MaxMs, long? AvgWaitMs, int Failed, long FailedMs,
    int Cancelled);

/// <summary>Рядок групи.</summary>
/// <param name="Key">Ключ групи в межах відповіді.</param>
/// <param name="JobCode">Код задачі — лише для групування <c>type</c>.</param>
/// <param name="Kind">
/// Вид перерахунку (<see cref="JobListKinds"/>) — лише для <c>type</c> і коду перерахунку; інакше <c>null</c>.
/// </param>
/// <param name="ProjectId">Проєкт — для <c>project</c> і <c>document</c>; <c>null</c> — без проєкту.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="DocumentId">Документ — лише для <c>document</c>; <c>null</c> — запуски без документа.</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="DocumentNameL10n">Назва документа.</param>
/// <param name="UserId">Автор — лише для <c>author</c>; <c>null</c> — системні задачі.</param>
/// <param name="UserDisplayName">Ім'я автора.</param>
/// <param name="Runs">Запусків.</param>
/// <param name="TotalMs">Сумарний час, мс.</param>
/// <param name="MedianMs">Медіана тривалості, мс.</param>
/// <param name="P95Ms">95-й перцентиль, мс.</param>
/// <param name="MaxMs">Найдовший запуск, мс.</param>
/// <param name="Failed">Провалених.</param>
/// <param name="PreviousRuns">Запусків у попередньому вікні.</param>
/// <param name="PreviousP95Ms">95-й перцентиль попереднього вікна, мс; <c>null</c> — запусків не було.</param>
public sealed record JobStatisticsGroup(
    string Key, string? JobCode, string? Kind, int? ProjectId, string? ProjectCode, long? DocumentId,
    string? DocumentKey, LocalizedText? DocumentNameL10n, int? UserId, string? UserDisplayName,
    int Runs, long TotalMs, long MedianMs, long P95Ms, long MaxMs, int Failed, int PreviousRuns, long? PreviousP95Ms);

/// <summary>Один із найдовших запусків.</summary>
/// <param name="JobId">Ідентифікатор задачі в журналі (рядок журналу міг уже зникнути чи бути перезаписаний).</param>
/// <param name="JobCode">Код задачі.</param>
/// <param name="Kind">Вид перерахунку; інакше <c>null</c>.</param>
/// <param name="State">Кінцевий стан.</param>
/// <param name="StartedAt">Старт, UTC.</param>
/// <param name="DurationMs">Тривалість, мс.</param>
/// <param name="TypicalMs">Медіана тривалості запусків того самого типу у вікні, мс.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="DocumentNameL10n">Назва документа.</param>
/// <param name="UserId">Автор.</param>
/// <param name="CreatedByDisplayName">Ім'я автора; <c>null</c> — системна.</param>
public sealed record JobStatisticsSlowRun(
    string JobId, string JobCode, string? Kind, string State, DateTime StartedAt, long DurationMs, long TypicalMs,
    int? ProjectId, string? ProjectCode, long? DocumentId, string? DocumentKey, LocalizedText? DocumentNameL10n,
    int? UserId, string? CreatedByDisplayName);

/// <summary>Навантаження за одну годину.</summary>
/// <param name="Start">Початок години, UTC.</param>
/// <param name="BusyMs">Скільки часу в цій годині задачі виконувались (сума по всіх запусках), мс.</param>
/// <param name="Runs">Скільки запусків стартувало в цій годині.</param>
/// <param name="MaxWaitMs">Найдовше очікування в черзі серед запусків, що стартували в цій годині, мс.</param>
public sealed record JobStatisticsHour(DateTime Start, long BusyMs, int Runs, long MaxWaitMs);

/// <summary>Розрахунок статистики з прочитаних запусків. Чиста функція: ні бази, ні годинника.</summary>
/// <remarks>
/// ⚠ Тривалість — від старту до завершення запуску; очікування в черзі рахується окремо і лише для першої спроби
/// (у повторі між постановкою і стартом стоїть пауза ретраю — як у <c>JobsSummary.AvgStartLatencyMs</c>).
///
/// ⚠ Перцентиль — методом найближчого рангу: значення, яке справді спостерігалось, а не інтерпольоване.
/// </remarks>
public static class JobStatisticsCalculator
{
    /// <summary>Групування за типом задачі.</summary>
    public const string ByType = "type";

    /// <summary>Групування за проєктом.</summary>
    public const string ByProject = "project";

    /// <summary>Групування за документом.</summary>
    public const string ByDocument = "document";

    /// <summary>Групування за автором.</summary>
    public const string ByAuthor = "author";

    /// <summary>Усі групування.</summary>
    public static readonly string[] Groupings = [ByType, ByProject, ByDocument, ByAuthor];

    /// <summary>Скільки груп віддається (найбільші за сумарним часом).</summary>
    public const int MaxGroups = 200;

    /// <summary>Скільки найдовших запусків віддається.</summary>
    public const int SlowestCount = 5;

    private const long HourTicks = TimeSpan.TicksPerHour;

    /// <summary>Рахує статистику.</summary>
    /// <param name="current">Запуски вікна.</param>
    /// <param name="previous">Запуски попереднього вікна.</param>
    /// <param name="from">Початок вікна, UTC.</param>
    /// <param name="to">Кінець вікна, UTC.</param>
    /// <param name="compareFrom">Початок попереднього вікна, UTC.</param>
    /// <param name="groupBy">Групування з <see cref="Groupings"/>.</param>
    /// <param name="truncated">Чи обрізане читання.</param>
    public static JobStatistics Compute(
        IReadOnlyList<JobRun> current, IReadOnlyList<JobRun> previous, DateTime from, DateTime to,
        DateTime compareFrom, string groupBy, bool truncated)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(previous);

        if (!Groupings.Contains(groupBy, StringComparer.Ordinal))
        {
            throw new ArgumentOutOfRangeException(nameof(groupBy), groupBy, "Невідоме групування.");
        }

        var previousByKey = previous
            .GroupBy(run => KeyOf(run, groupBy), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(DurationMs).ToList(), StringComparer.Ordinal);

        var all = current
            .GroupBy(run => KeyOf(run, groupBy), StringComparer.Ordinal)
            .Select(g =>
            {
                var first = g.First();
                var durations = Sorted(g.Select(DurationMs));
                previousByKey.TryGetValue(g.Key, out var before);

                return new JobStatisticsGroup(
                    g.Key,
                    groupBy == ByType ? first.JobCode : null,
                    groupBy == ByType ? KindOf(first) : null,
                    groupBy is ByProject or ByDocument ? first.ProjectId : null,
                    null,
                    groupBy == ByDocument ? first.DocumentId : null,
                    null,
                    null,
                    groupBy == ByAuthor ? first.UserId : null,
                    null,
                    durations.Count,
                    durations.Sum(),
                    Percentile(durations, 0.5),
                    Percentile(durations, 0.95),
                    durations[^1],
                    g.Count(IsFailed),
                    before?.Count ?? 0,
                    before is { Count: > 0 } ? Percentile(Sorted(before), 0.95) : null);
            })
            .OrderByDescending(group => group.TotalMs)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .ToList();

        // «Типова» тривалість найдовших запусків — завжди за ТИПОМ, хоч би як групувалась таблиця.
        var typical = current
            .GroupBy(TypeKeyOf, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Percentile(Sorted(g.Select(DurationMs)), 0.5), StringComparer.Ordinal);

        var slowest = current
            .OrderByDescending(DurationMs)
            .ThenBy(run => run.JobId, StringComparer.Ordinal)
            .Take(SlowestCount)
            .Select(run => new JobStatisticsSlowRun(
                run.JobId, run.JobCode, KindOf(run), run.State, run.StartedAt, DurationMs(run),
                typical[TypeKeyOf(run)], run.ProjectId, null, run.DocumentId, null, null, run.UserId, null))
            .ToList();

        return new JobStatistics(
            from, to, compareFrom, groupBy, truncated, TotalsOf(current), TotalsOf(previous),
            all.Take(MaxGroups).ToList(), all.Count, slowest, HoursOf(current, from, to));
    }

    /// <summary>Тривалість запуску, мс; від'ємна (розсинхрон годинників процесів) → 0.</summary>
    /// <param name="run">Запуск.</param>
    public static long DurationMs(JobRun run)
        => Math.Max(0, (long)(run.FinishedAt - run.StartedAt).TotalMilliseconds);

    /// <summary>Очікування в черзі, мс; <c>null</c> — задача за розкладом або повтор.</summary>
    /// <param name="run">Запуск.</param>
    public static long? WaitMs(JobRun run)
        => run.CreatedAt is { } created && run.Attempt is null or 1
            ? Math.Max(0, (long)(run.StartedAt - created).TotalMilliseconds)
            : null;

    /// <summary>Перцентиль методом найближчого рангу.</summary>
    /// <param name="sorted">Значення за зростанням; не порожній.</param>
    /// <param name="fraction">Частка в межах (0, 1].</param>
    public static long Percentile(IReadOnlyList<long> sorted, double fraction)
    {
        ArgumentNullException.ThrowIfNull(sorted);
        ArgumentOutOfRangeException.ThrowIfZero(sorted.Count);

        var rank = (int)Math.Ceiling(fraction * sorted.Count);

        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }

    private static JobStatisticsTotals TotalsOf(IReadOnlyList<JobRun> runs)
    {
        if (runs.Count == 0)
        {
            return new JobStatisticsTotals(0, 0, null, null, null, null, 0, 0, 0);
        }

        var durations = Sorted(runs.Select(DurationMs));
        var waits = runs.Select(WaitMs).Where(wait => wait is not null).Select(wait => wait!.Value).ToList();

        return new JobStatisticsTotals(
            runs.Count,
            durations.Sum(),
            Percentile(durations, 0.5),
            Percentile(durations, 0.95),
            durations[^1],
            waits.Count == 0 ? null : (long)Math.Round(waits.Average()),
            runs.Count(IsFailed),
            runs.Where(IsFailed).Sum(DurationMs),
            runs.Count(run => string.Equals(run.State, "Cancelled", StringComparison.Ordinal)));
    }

    /// <summary>Розкладає запуски по годинах UTC: час виконання ділиться між годинами, які запуск перетнув.</summary>
    private static List<JobStatisticsHour> HoursOf(IReadOnlyList<JobRun> runs, DateTime from, DateTime to)
    {
        var busy = new Dictionary<long, long>();
        var started = new Dictionary<long, (int Runs, long MaxWaitMs)>();

        foreach (var run in runs)
        {
            var begin = run.StartedAt < from ? from : run.StartedAt;
            var end = run.FinishedAt > to ? to : run.FinishedAt;

            for (var cursor = begin; cursor < end;)
            {
                var hour = cursor.Ticks / HourTicks;
                var next = new DateTime((hour + 1) * HourTicks, DateTimeKind.Utc);
                var until = next < end ? next : end;

                busy[hour] = busy.GetValueOrDefault(hour) + (long)(until - cursor).TotalMilliseconds;
                cursor = until;
            }

            if (run.StartedAt >= from && run.StartedAt < to)
            {
                var hour = run.StartedAt.Ticks / HourTicks;
                var (count, maxWait) = started.GetValueOrDefault(hour);

                started[hour] = (count + 1, Math.Max(maxWait, WaitMs(run) ?? 0));
            }
        }

        return busy.Keys
            .Union(started.Keys)
            .Order()
            .Select(hour =>
            {
                var (count, maxWait) = started.GetValueOrDefault(hour);

                return new JobStatisticsHour(
                    new DateTime(hour * HourTicks, DateTimeKind.Utc), busy.GetValueOrDefault(hour), count, maxWait);
            })
            .ToList();
    }

    private static bool IsFailed(JobRun run) => string.Equals(run.State, "Failed", StringComparison.Ordinal);

    private static List<long> Sorted(IEnumerable<long> values)
    {
        var list = values.ToList();
        list.Sort();

        return list;
    }

    /// <summary>Вид перерахунку: перерахунок проєкту й документа мають один код задачі, але це різна робота.</summary>
    private static string? KindOf(JobRun run)
        => !string.Equals(run.JobCode, JobListKinds.RecalculationJobCode, StringComparison.Ordinal)
            ? null
            : run.DocumentId is null ? JobListKinds.ProjectRecalculation : JobListKinds.DocumentRecalculation;

    private static string TypeKeyOf(JobRun run) => KindOf(run) is { } kind ? $"{run.JobCode}|{kind}" : run.JobCode;

    private static string KeyOf(JobRun run, string groupBy)
        => groupBy switch
        {
            ByType => TypeKeyOf(run),
            ByProject => Invariant(run.ProjectId),
            ByDocument => run.DocumentId is { } document ? Invariant(document) : $"p{Invariant(run.ProjectId)}",
            _ => Invariant(run.UserId),
        };

    private static string Invariant(long? value)
        => value is { } known ? known.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";
}
