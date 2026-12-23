using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture (DESIGN §3): проба змін власного запиту. Закритий місяць, чиї «ID + час зміни» в таблицях гілок не
/// змінились від останнього повного читання цим потоком, не перечитується; проба вʼюхи спільна для потоків одного джерела.
/// До правки власний запит без <c>@Modified</c> читав УСІ місяці діапазону на кожному синку (live 17.12: потік 19 — 1 195 с,
/// 1 376 рядків, 0 змін).
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    private static readonly IReadOnlyList<object?[]> ProbeRows =
    [
        Row("A", Utc(2026, 3, 5, 0), Utc(2026, 3, 6, 0)),
        Row("B", Utc(2026, 7, 5, 0), Utc(2026, 7, 6, 0)),
        Row("C", Utc(2026, 12, 2, 0), Utc(2026, 12, 3, 0)),
    ];

    private static (CalcSubjectSyncHandler Handler, FakeView Source) ProbeSetup(Func<DateTime>? now = null, CalcSubjectSyncOptions? options = null)
    {
        var (handler, _, source, _) = Create(subject: Subject with { SourceQuery = SplitQuery }, now: now, options: options);
        source.ProbeEnabled = true;
        FirstBranchRows(source, ProbeRows);
        return (handler, source);
    }

    private static List<DateTime> MonthsRead(FakeView source, int fromCall)
        => [.. source.FullCalls.Skip(fromCall).Select(c => (DateTime)c.Parameters["PeriodStart"]!).Distinct().Order()];

    /// <summary>
    /// Другий синк без змін у джерелі: закриті місяці (січень — листопад) не перечитуються, лише поточний грудень (обидві гілки);
    /// проба — зі спільного кешу (без запиту).
    /// </summary>
    /// <remarks>Мутація: <see cref="SyncProbeMemory.Unchanged"/> завжди «ні» — другий синк читає 24 рази, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    public async Task Другий_синк_без_змін_не_перечитує_закриті_місяці()
    {
        var (handler, source) = ProbeSetup();

        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(24, source.FullCalls.Count); // 12 місяців × 2 гілки
        Assert.Equal(22, source.ProbeCalls.Count); // 11 закритих місяців × 2 таблиці
        var before = source.FullCalls.Count;
        var probes = source.ProbeCalls.Count;

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal([Utc(2026, 12, 1, 0)], MonthsRead(source, before));
        Assert.Equal(2, source.FullCalls.Count - before);
        Assert.Equal(probes, source.ProbeCalls.Count);
    }

    /// <summary>Зміна часу зміни події в березні: перечитується березень (і поточний грудень), решта закритих — ні.</summary>
    /// <remarks>Мутація: відбиток без часу зміни — березень не перечитано, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    public async Task Змінена_подія_перечитує_лише_свій_місяць()
    {
        var now = Now;
        var (handler, source) = ProbeSetup(() => now);
        await handler.SyncAsync(SubjectId, null, default);
        var before = source.FullCalls.Count;

        FirstBranchRows(source, [Row("A", Utc(2026, 3, 5, 0), Utc(2026, 12, 9, 0), 2m), ProbeRows[1], ProbeRows[2]]);
        now = Now.AddMinutes(10); // спільний кеш проби (5 хв) минув

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal([Utc(2026, 3, 1, 0), Utc(2026, 12, 1, 0)], MonthsRead(source, before));
    }

    /// <summary>Повне читання місяця старше за <see cref="CalcSubjectSyncOptions.ProbeFullRefresh"/> — усі місяці читаються знову.</summary>
    /// <remarks>Мутація: вік повного читання не перевіряється — 2 читання замість 24, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    public async Task Застаріле_повне_читання_перечитується()
    {
        var now = Now;
        var (handler, source) = ProbeSetup(() => now);
        await handler.SyncAsync(SubjectId, null, default);
        var before = source.FullCalls.Count;

        now = Now.AddHours(25);
        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(24, source.FullCalls.Count - before);
    }

    /// <summary>
    /// Інший потік того ж джерела над тими самими вʼюхами одразу після першого: проба не повторюється (спільний кеш), а місяці він
    /// читає повністю (власної памʼяті ще немає).
    /// </summary>
    /// <remarks>Мутація: спільний кеш вимкнено — ще 22 проби, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    public async Task Проба_вʼюхи_спільна_для_потоків_джерела()
    {
        var (handler, source) = ProbeSetup();
        await handler.SyncAsync(SubjectId, null, default);
        var probes = source.ProbeCalls.Count;
        var before = source.FullCalls.Count;

        await handler.SyncAsync(SubjectId + 1, null, default);

        Assert.Equal(probes, source.ProbeCalls.Count);
        Assert.Equal(24, source.FullCalls.Count - before);
    }

    /// <summary>Проба вимкнена налаштуванням (0 год) — як до правки: без проби, усі місяці щоразу.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    public async Task Проба_вимкнена_читає_все()
    {
        var options = new CalcSubjectSyncOptions(TimeSpan.FromSeconds(30), TimeSpan.Zero).WithProbe(0);
        var (handler, source) = ProbeSetup(options: options);

        await handler.SyncAsync(SubjectId, null, default);
        await handler.SyncAsync(SubjectId, null, default);

        Assert.Empty(source.ProbeCalls);
        Assert.Equal(48, source.FullCalls.Count);
    }

    /// <summary>
    /// ✎ integ-pi-read-architecture: синк, запущений людиною, проходить чергу джерела перед синками розкладу, що ще чекають.
    /// </summary>
    /// <remarks>Мутація: черга FIFO — розклад іде першим, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-2")]
    public async Task Синк_людини_проходить_чергу_джерела_перед_розкладом()
    {
        var gate = new CalcSubjectSyncGate();
        var order = new List<string>();
        var holder = await gate.EnterAsync(2, false, default);

        // Called directly, not on another thread: a waiter is in the queue before the first await returns.
        async Task EnterAsync(string who, bool priority)
        {
            using var _ = await gate.EnterAsync(2, priority, default);
            order.Add(who); // one at a time by the gate itself
        }

        var scheduled = EnterAsync("schedule", priority: false);
        Assert.Equal(2, gate.Ahead(2, priority: false));
        var user = EnterAsync("user", priority: true);
        Assert.Equal(3, gate.Ahead(2, priority: false));

        holder.Dispose();
        await Task.WhenAll(scheduled, user).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["user", "schedule"], order);
    }

    /// <summary>Скасований очікувач не займає черги: наступний проходить.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-2")]
    public async Task Скасований_очікувач_черги_не_блокує_джерело()
    {
        var gate = new CalcSubjectSyncGate();
        var holder = await gate.EnterAsync(2, false, default);
        using var cancel = new CancellationTokenSource();
        var waiting = gate.EnterAsync(2, true, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        holder.Dispose();
        using var next = await gate.EnterAsync(2, false, default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(next);
    }
}
