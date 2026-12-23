using System.Globalization;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ debts-evidence-3 (картка integ-pi-data-flow, AC-0 / AC-P): синк потоку звітує «місяць N з M (yyyy-MM), прочитано R рядків»
/// на початку КОЖНОГО шматка — <see cref="CalcSubjectSyncProgressReport.StepAsync"/> мав тести, але не мав жодного виклику в
/// <c>src</c>, тож людина бачила лише «починаємо» до самого підсумку. Крок береться з того, що цикл уже знає: кількість читань
/// джерела і звернень до сховища — та сама, що без звіту.
/// </summary>
/// <remarks>
/// Мутації: прибрати виклик <c>StepAsync</c> з циклу шматків — 0 кроків замість 12, червоне; звіт ПІСЛЯ читання шматка — порядок
/// «крок, читання» червоний; <c>rows</c> з поточного шматка (а не з попередніх) — «0…11» червоне.
/// </remarks>
public sealed partial class CalcSubjectSyncHandlerTests
{
    private static IReadOnlyList<object?[]> MonthlyRows()
        => [.. Enumerable.Range(1, 12).Select(m => new object?[]
            { string.Create(CultureInfo.InvariantCulture, $"E{m:00}"), Utc(2026, m, 5, 0), Utc(2026, m, 6, 0), 1m })];

    private static readonly string[] StepThenRead = ["step", "read"];

    private static IEnumerable<string> Texts(int from, int count)
        => Enumerable.Range(from, count).Select(i => i.ToString(CultureInfo.InvariantCulture));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-PROGRESS")]
    public async Task AC0_синк_12_місяців_звітує_крок_на_кожен_шматок_без_зайвих_читань()
    {
        // Без звіту — скільки читань джерела, записів і звернень до сховища дає той самий синк.
        var (plain, plainStore, plainSource, _) = Create();
        plainSource.Rows = MonthlyRows();
        var plainWrites = Capture(plainStore);
        await plain.SyncAsync(SubjectId, null, default);

        var (handler, store, source, _) = Create();
        source.Rows = MonthlyRows();
        var writes = Capture(store);
        var order = new List<string>();
        source.BeforeRead = (_, _, _) =>
        {
            order.Add("read");
            return Task.CompletedTask;
        };
        var progress = new ProgressLog(order);

        await handler.SyncAsync(SubjectId, null, progress, default);

        var steps = progress.Steps;
        Assert.Equal(12, steps.Count);
        Assert.Equal(Texts(1, 12), steps.Select(s => s.Params!["step"]));
        Assert.All(steps, s => Assert.Equal("12", s.Params!["steps"]));
        Assert.Equal(
            Enumerable.Range(1, 12).Select(m => string.Create(CultureInfo.InvariantCulture, $"2026-{m:00}")),
            steps.Select(s => s.Params!["period"]));

        // Прочитано ДОСІ (попередні шматки): по одному рядку на місяць.
        Assert.Equal(Texts(0, 12), steps.Select(s => s.Params!["rows"]));

        // Відсоток — частка завершених шматків, не спадає і до підсумку не більше 99.
        var percents = progress.Reports.Select(r => r.Percent).ToList();
        Assert.Equal(Enumerable.Range(1, 12).Select(i => CalcSubjectSyncProgressReport.Percent(i, 12)), percents);
        Assert.All(percents, p => Assert.InRange(p, 0, 99));
        Assert.Equal(percents.Order(), percents);

        // Рівно один крок перед кожним читанням шматка; після останнього шматка — нічого (100 пише задача).
        Assert.Equal(Enumerable.Range(0, 12).SelectMany(_ => StepThenRead), order);

        // Жодного зайвого запиту: ті самі читання джерела, записи й звернення до сховища, що без звіту.
        Assert.Equal(plainSource.Calls.Count, source.Calls.Count);
        Assert.Equal(12, source.Calls.Count);
        Assert.Equal(plainWrites.Count, writes.Count);
        Assert.Equal(plainStore.ReceivedCalls().Count(), store.ReceivedCalls().Count());
    }

    /// <summary>Збій читання третього місяця: виняток той самий, кроки — лише 1…3, після збою прогрес не пишеться.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-PROGRESS")]
    public async Task ACP_збій_шматка_не_змінює_винятку_і_зупиняє_кроки()
    {
        var (handler, store, source, _) = Create();
        source.Rows = MonthlyRows();
        var writes = Capture(store);
        source.BeforeRead = (_, interval, _) => interval.FromUtc.Month == 3
            ? throw new InvalidOperationException("source down")
            : Task.CompletedTask;
        var progress = new ProgressLog([]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.SyncAsync(SubjectId, null, progress, default));

        Assert.Equal(Texts(1, 3), progress.Steps.Select(s => s.Params!["step"]));
        Assert.Equal(Texts(0, 3), progress.Steps.Select(s => s.Params!["rows"]));
        Assert.Equal(2, writes.Count);
        await store.Received(1).RecordSyncFailureAsync(SubjectId, Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Прогрес, який не пишеться, синк не валить: усі 12 читань і записів на місці, збою синку немає.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-PROGRESS")]
    public async Task Рядок_прогресу_що_не_пишеться_не_робить_синк_збійним()
    {
        var (handler, store, source, _) = Create();
        source.Rows = MonthlyRows();
        var writes = Capture(store);
        var progress = new ProgressLog([]) { Fail = new InvalidOperationException("job store down") };

        await handler.SyncAsync(SubjectId, null, progress, default);

        Assert.Equal(12, source.Calls.Count);
        Assert.Equal(12, writes.Count);
        Assert.Equal(1, progress.Attempts); // після першої відмови звіт мовчить, а не б'ється щошматка
        await store.DidNotReceive().RecordSyncFailureAsync(SubjectId, Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Скасування під час запису прогресу все ще зупиняє синк.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-PROGRESS")]
    public async Task Скасування_під_час_запису_прогресу_зупиняє_синк()
    {
        var (handler, _, source, _) = Create();
        source.Rows = MonthlyRows();
        using var cts = new CancellationTokenSource();
        var progress = new ProgressLog([]) { Fail = new OperationCanceledException(cts.Token), CancelOnFail = cts };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.SyncAsync(SubjectId, null, progress, cts.Token));
    }

    /// <summary>Прогрес задачі: усі звіти; крок шматка ще й позначається в спільному порядку подій.</summary>
    private sealed class ProgressLog(List<string> order) : IJobProgress
    {
        public List<(int Percent, string? Message)> Reports { get; } = [];

        /// <summary>Що кидає запис кроку шматка (null - пише як звичайно).</summary>
        public Exception? Fail { get; init; }

        public CancellationTokenSource? CancelOnFail { get; init; }

        public int Attempts { get; private set; }


        public List<JobProgressMessageEnvelope> Steps
            => [.. Reports
                .Select(r => JobProgressMessageCodec.TryDecode(r.Message, out var envelope) ? envelope : null)
                .OfType<JobProgressMessageEnvelope>()
                .Where(e => string.Equals(e.Key, CalcSubjectSyncProgressReport.StepKey, StringComparison.Ordinal))];

        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            if (Fail is not null && JobProgressMessageCodec.TryDecode(message, out var failing)
                && string.Equals(failing.Key, CalcSubjectSyncProgressReport.StepKey, StringComparison.Ordinal))
            {
                Attempts++;
                CancelOnFail?.Cancel();
                throw Fail;
            }

            Reports.Add((percent, message));
            order.Add(JobProgressMessageCodec.TryDecode(message, out var envelope)
                      && string.Equals(envelope.Key, CalcSubjectSyncProgressReport.StepKey, StringComparison.Ordinal)
                ? "step"
                : "other:" + message);
            return Task.CompletedTask;
        }
    }
}
