using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ project-window (етап 4d, §7.5): рядки «без проєкту» — синк їх зберігає, але прогін місяця не ставить, доки в місяця
/// немає активного проєкту-власника; коли власник з'являється, місяць із рядками без жодного прогону ставиться сам.
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    /// <summary>
    /// Чернетка проєкту (рішення 23-A): її інтервал читається й рядки зберігаються, але місяць не рахується й лишається
    /// брудним до активації. Активний проєкт і чернетка під старими правилами — прогін ставиться, як доти.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): у <c>EnqueueDirtyAsync</c> не питати <c>StreamOwner.WithoutProject</c> — червоний випадок
    /// «чернетка під новими»; у <c>WithoutProject</c> не зважати на <c>Enforced</c> — червоний «чернетка під старими».
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task Місяць_чернетки_під_новими_правилами_зберігається_але_не_ставиться(bool enforced, bool draft, bool queued)
    {
        var link = Project2026 with { Enforced = enforced, Draft = draft };
        var (handler, store, source, jobs) = Create(links: [link]);
        store.PeriodsWithRunsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns((IReadOnlySet<int>?)null);
        source.Rows = [["E1", Utc(2026, 6, 5, 0), Utc(2026, 6, 6, 0), 1m]];
        var writes = Capture(store);
        var cleared = new List<int>();
        store.When(s => s.ClearDirtyPeriodsAsync(SubjectId, Arg.Any<IReadOnlyList<int>>(), Arg.Any<CancellationToken>()))
            .Do(ci => cleared.AddRange(ci.ArgAt<IReadOnlyList<int>>(1)));

        var result = await handler.SyncAsync(SubjectId, null, default);

        // Рядок збережено й місяць позначено зміненим за будь-яких правил.
        Assert.Equal(["E1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal([202606], writes.SelectMany(w => w.ChangedPeriods ?? []).Distinct());
        Assert.Equal(queued ? [202606] : [], result.EnqueuedPeriods);
        Assert.Equal(queued ? [202606] : [], cleared);
        await jobs.Received(queued ? 1 : 0).EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202606), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    /// <summary>
    /// Місяць без власника (грудень 2025 дістає запас читання проєкту 2026): під новими правилами на ВСІХ прив'язках рядок
    /// зберігається, прогін не ставиться; ✎ fx-flert-sync-months-outside-project: під старими — теж не ставиться (місяць поза
    /// датами проєкту).
    /// </summary>
    /// <remarks>Мутація (локально): у <c>WithoutProject</c> місяць без власника завжди <c>false</c> — червоний випадок <c>true</c>.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Місяць_без_власника_під_новими_правилами_зберігається_але_не_ставиться(bool enforced)
    {
        var link = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 31, 0, [])
        {
            Enforced = enforced,
        };
        var (handler, store, source, _) = Create(links: [link]);
        store.PeriodsWithRunsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns((IReadOnlySet<int>?)null);
        source.Rows =
        [
            ["E0", Utc(2025, 12, 20, 0), Utc(2025, 12, 21, 0), 1m],
            ["E1", Utc(2026, 1, 5, 0), Utc(2026, 1, 6, 0), 1m],
        ];
        var writes = Capture(store);

        var result = await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["E0", "E1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey).Order());
        // ✎ fx-flert-sync-months-outside-project (AC-1): 202512 lies outside the project dates — not queued under either rules.
        Assert.Equal([202601], result.EnqueuedPeriods);
    }

    /// <summary>
    /// «Поява власника»: місяць із рядками, які джерело більше не змінює (дельта порожня), ставиться до перерахунку, коли в
    /// нього є власник під новими правилами з відкритим вікном і ще немає жодного прогону. Є прогін, вікно закрите, власник —
    /// чернетка або старі правила — нічого не ставиться (під старими правилами сховище навіть не питається).
    /// </summary>
    /// <remarks>
    /// Мутації (локально): не додавати «появу власника» до змінених періодів — червоний перший випадок; не зважати на
    /// наявний прогін — червоний другий; не зважати на вікно чи чернетку — червоні третій і четвертий.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true, false, false, 1, true)]
    [InlineData(true, true, false, 1, false)]
    [InlineData(true, false, false, -1, false)]
    [InlineData(true, false, true, 1, false)]
    [InlineData(false, false, false, 1, false)]
    public async Task Місяць_з_рядками_без_прогону_ставиться_коли_зявився_власник(
        bool enforced, bool hasRun, bool draft, int windowEndsInDays, bool queued)
    {
        var link = Project2026 with { Enforced = enforced, Draft = draft, WindowEndsAtUtc = Now.AddDays(windowEndsInDays) };
        var (handler, store, source, _) = Create(links: [link]);
        store.PeriodsWithRunsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(hasRun ? new HashSet<int> { 202606 } : new HashSet<int>());
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([link]), Utc(2026, 9, 1, 0), null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([new CalcSubjectRowHead("E1", "E1", Utc(2026, 6, 5, 0), 202606, "x")]);

        // Подія в джерелі є (звірка її бачить), але змінена ДО водяного знаку: дельта її не повертає.
        source.Rows = [["E1", Utc(2026, 6, 5, 0), Utc(2026, 8, 1, 0), 1m]];
        var writes = Capture(store);

        var result = await handler.SyncAsync(SubjectId, null, default);

        Assert.Empty(writes.SelectMany(w => w.Upserts));
        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
        Assert.Equal(queued ? [202606] : [], writes.SelectMany(w => w.ChangedPeriods ?? []).Distinct());
        Assert.Equal(queued ? [202606] : [], result.EnqueuedPeriods);
        await store.Received(enforced ? 1 : 0).PeriodsWithRunsAsync(SubjectId, Arg.Any<CancellationToken>());
    }
}
