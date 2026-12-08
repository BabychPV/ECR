using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// Розрахунок статистики продуктивності задач (<see cref="JobStatisticsCalculator"/>): підсумки, групи з трендом,
/// найдовші запуски, погодинне навантаження.
/// </summary>
/// <remarks>
/// ⛔ Мутації: рахувати очікування й для повторів (прибрати <c>Attempt is null or 1</c>) — червоний
/// <see cref="Очікування_рахується_лише_для_першої_спроби_поставленої_задачі"/>; не ділити запуск між годинами —
/// червоний <see cref="Запуск_через_межу_години_ділить_час_між_годинами_і_обрізається_вікном"/>; групувати перерахунок
/// проєкту й документа разом — червоний <see cref="Перерахунок_проєкту_і_документа_різні_типи"/>.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class JobStatisticsCalculatorTests
{
    private static readonly DateTime From = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(7);
    private static readonly DateTime CompareFrom = From.AddDays(-7);
    private static readonly string Recalc = JobListKinds.RecalculationJobCode;

    private static JobRun Run(
        string code, DateTime start, int seconds, string state = "Succeeded", int? waitSeconds = null,
        int? attempt = 1, int? user = null, long? document = null, int? project = null, string? id = null)
        => new(
            id ?? $"job-{Guid.NewGuid():N}", code, state, start, start.AddSeconds(seconds),
            waitSeconds is { } wait ? start.AddSeconds(-wait) : null, attempt, user, document, project);

    private static JobStatistics Compute(
        IReadOnlyList<JobRun> current, IReadOnlyList<JobRun>? previous = null,
        string groupBy = JobStatisticsCalculator.ByType)
        => JobStatisticsCalculator.Compute(current, previous ?? [], From, To, CompareFrom, groupBy, truncated: false);

    [Fact]
    public void Порожнє_вікно_дає_нулі_без_перцентилів()
    {
        var result = Compute([]);

        Assert.Equal(new JobStatisticsTotals(0, 0, null, null, null, null, 0, 0, 0), result.Totals);
        Assert.Empty(result.Groups);
        Assert.Empty(result.Slowest);
        Assert.Empty(result.Hours);
        Assert.Equal(0, result.GroupCount);
    }

    [Fact]
    public void Підсумок_медіана_і_p95_методом_найближчого_рангу_провали_окремо()
    {
        // 20 запусків: 1..20 с. Медіана (ранг 10) = 10 с, p95 (ранг 19) = 19 с.
        var runs = Enumerable.Range(1, 20)
            .Select(n => Run("A", From.AddHours(n), n, n == 20 ? "Failed" : n == 19 ? "Cancelled" : "Succeeded"))
            .ToList();

        var totals = Compute(runs).Totals;

        Assert.Equal(20, totals.Runs);
        Assert.Equal(210_000, totals.TotalMs);
        Assert.Equal(10_000, totals.MedianMs);
        Assert.Equal(19_000, totals.P95Ms);
        Assert.Equal(20_000, totals.MaxMs);
        Assert.Equal(1, totals.Failed);
        Assert.Equal(20_000, totals.FailedMs);
        Assert.Equal(1, totals.Cancelled);
        Assert.Null(totals.AvgWaitMs);
    }

    [Fact]
    public void Очікування_рахується_лише_для_першої_спроби_поставленої_задачі()
    {
        var runs = new[]
        {
            Run("A", From.AddHours(1), 5, waitSeconds: 10),
            Run("A", From.AddHours(2), 5, waitSeconds: 30, attempt: null),
            // Повтор: між постановкою і стартом — пауза ретраю, а не черга.
            Run("A", From.AddHours(3), 5, waitSeconds: 900, attempt: 2),
            // За розкладом: постановки не було.
            Run("A", From.AddHours(4), 5),
        };

        var result = Compute(runs);

        Assert.Equal(20_000, result.Totals.AvgWaitMs);
        Assert.Equal(30_000, result.Hours.Max(hour => hour.MaxWaitMs));
    }

    [Fact]
    public void Групи_за_сумарним_часом_з_трендом_до_попереднього_вікна()
    {
        var current = new[]
        {
            Run("Fast", From.AddHours(1), 1),
            Run("Fast", From.AddHours(2), 3),
            Run("Slow", From.AddHours(3), 100, state: "Failed"),
        };
        var previous = new[]
        {
            Run("Fast", CompareFrom.AddHours(1), 2),
            Run("Gone", CompareFrom.AddHours(2), 50),
        };

        var result = Compute(current, previous);

        Assert.Equal(["Slow", "Fast"], result.Groups.Select(group => group.Key));
        Assert.Equal(2, result.GroupCount);

        var slow = result.Groups[0];
        Assert.Equal((1, 100_000L, 100_000L, 100_000L, 1), (slow.Runs, slow.TotalMs, slow.P95Ms, slow.MaxMs, slow.Failed));
        Assert.Equal((0, (long?)null), (slow.PreviousRuns, slow.PreviousP95Ms));

        var fast = result.Groups[1];
        Assert.Equal((2, 4_000L, 1_000L, 3_000L), (fast.Runs, fast.TotalMs, fast.MedianMs, fast.P95Ms));
        Assert.Equal((1, (long?)2_000), (fast.PreviousRuns, fast.PreviousP95Ms));
        Assert.Equal("Fast", fast.JobCode);

        Assert.Equal(2, result.Previous.Runs);
    }

    [Fact]
    public void Перерахунок_проєкту_і_документа_різні_типи()
    {
        var runs = new[]
        {
            Run(Recalc, From.AddHours(1), 60, project: 7),
            Run(Recalc, From.AddHours(2), 5, document: 11, project: 7),
            Run(Recalc, From.AddHours(3), 7, document: 12, project: 7),
        };

        var groups = Compute(runs).Groups;

        Assert.Equal(
            [JobListKinds.ProjectRecalculation, JobListKinds.DocumentRecalculation],
            groups.Select(group => group.Kind));
        Assert.Equal([1, 2], groups.Select(group => group.Runs));
    }

    [Fact]
    public void Групування_за_проєктом_документом_і_автором_несе_свій_ідентифікатор()
    {
        var runs = new[]
        {
            Run("A", From.AddHours(1), 10, user: 5, document: 11, project: 7),
            Run("A", From.AddHours(2), 20, user: 5, document: 12, project: 7),
            Run("A", From.AddHours(3), 30, project: 8),
            Run("A", From.AddHours(4), 1),
        };

        var byProject = Compute(runs, groupBy: JobStatisticsCalculator.ByProject).Groups;
        Assert.Equal([(int?)7, 8, null], byProject.Select(group => group.ProjectId));
        Assert.All(byProject, group => Assert.Null(group.JobCode));

        var byDocument = Compute(runs, groupBy: JobStatisticsCalculator.ByDocument).Groups;
        Assert.Equal([(long?)null, 12, 11, null], byDocument.Select(group => group.DocumentId));
        // Запуски без документа не зливаються між проєктами.
        Assert.Equal([(int?)8, 7, 7, null], byDocument.Select(group => group.ProjectId));

        var byAuthor = Compute(runs, groupBy: JobStatisticsCalculator.ByAuthor).Groups;
        Assert.Equal([(int?)null, 5], byAuthor.Select(group => group.UserId));
        Assert.Equal([2, 2], byAuthor.Select(group => group.Runs));
    }

    [Fact]
    public void Найдовші_запуски_з_типовою_тривалістю_свого_типу()
    {
        var runs = Enumerable.Range(1, 9)
            .Select(n => Run("A", From.AddHours(n), n, id: $"a{n}"))
            .Append(Run("A", From.AddHours(10), 500, id: "outlier", user: 3, document: 4, project: 2))
            .Append(Run("B", From.AddHours(11), 40, id: "b"))
            .ToList();

        var slowest = Compute(runs).Slowest;

        Assert.Equal(JobStatisticsCalculator.SlowestCount, slowest.Count);
        Assert.Equal(["outlier", "b", "a9", "a8", "a7"], slowest.Select(run => run.JobId));
        // Типова для «A» — медіана десяти запусків (ранг 5) = 5 с; для «B» — сам запуск.
        Assert.Equal((500_000L, 5_000L), (slowest[0].DurationMs, slowest[0].TypicalMs));
        Assert.Equal(40_000, slowest[1].TypicalMs);
        Assert.Equal(((int?)2, (long?)4, (int?)3), (slowest[0].ProjectId, slowest[0].DocumentId, slowest[0].UserId));
    }

    [Fact]
    public void Запуск_через_межу_години_ділить_час_між_годинами_і_обрізається_вікном()
    {
        var runs = new[]
        {
            // 00:50 → 02:10: 10 хв у нульовій годині, 60 у першій, 10 у другій.
            Run("A", From.AddMinutes(50), 80 * 60),
            // Стартував до вікна: у вікні — лише 30 хв нульової години, і «стартував» не рахується.
            Run("A", From.AddMinutes(-30), 60 * 60),
        };

        var hours = Compute(runs).Hours;

        Assert.Equal([From, From.AddHours(1), From.AddHours(2)], hours.Select(hour => hour.Start));
        Assert.Equal([40 * 60_000L, 60 * 60_000L, 10 * 60_000L], hours.Select(hour => hour.BusyMs));
        Assert.Equal([1, 0, 0], hours.Select(hour => hour.Runs));
    }

    [Fact]
    public void Груп_віддається_не_більше_стелі_а_лічильник_каже_скільки_їх_усього()
    {
        var runs = Enumerable.Range(1, JobStatisticsCalculator.MaxGroups + 5)
            .Select(n => Run("A", From.AddMinutes(n), n, document: n))
            .ToList();

        var result = Compute(runs, groupBy: JobStatisticsCalculator.ByDocument);

        Assert.Equal(JobStatisticsCalculator.MaxGroups, result.Groups.Count);
        Assert.Equal(JobStatisticsCalculator.MaxGroups + 5, result.GroupCount);
        Assert.Equal(JobStatisticsCalculator.MaxGroups + 5, result.Groups[0].DocumentId);
    }

    [Fact]
    public void Від_ємна_тривалість_через_розсинхрон_годинників_стає_нулем()
    {
        var start = From.AddHours(1);
        var skewed = new JobRun("skew", "A", "Succeeded", start, start.AddSeconds(-2), start.AddSeconds(3), 1, null, null, null);

        var totals = Compute([skewed]).Totals;

        Assert.Equal((0L, (long?)0), (totals.TotalMs, totals.AvgWaitMs));
    }

    [Fact]
    public void Невідоме_групування_відхиляється()
        => Assert.Throws<ArgumentOutOfRangeException>(() => Compute([], groupBy: "month"));
}
