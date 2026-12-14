// tests/Ecr.Application.Tests/Calculations/CalcSubjectSync/StreamFreezeTests.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ project-window (план 12.12, етап 4c, §7.4): місяці, заморожені проєктом-власником (<see cref="StreamFreeze"/>), —
/// вікно закрите або архів; лише під новими правилами потоків.
/// </summary>
/// <remarks>
/// Мутації (локально): не дивитись на <c>Enforced</c> у <see cref="StreamFreeze.Of"/> — червоне «старі правила нічого не
/// заморожують»; <c>&gt;=</c> → <c>&gt;</c> у порівнянні з кінцем вікна — червоне «рівно в момент кінця».
/// </remarks>
public sealed class StreamFreezeTests
{
    private static readonly DateTime End2026 = new(2027, 2, 14, 19, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime End2027 = new(2028, 2, 14, 19, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Старі_правила_нічого_не_заморожують_навіть_архівний_проєкт_із_закритим_вікном()
    {
        var old = Link(26, 2026, End2026) with { Archived = true };
        var freeze = StreamFreeze.Of([old, Link(27, 2027, End2027)], End2027.AddYears(1));

        Assert.Empty(freeze.WindowClosed);
        Assert.Empty(freeze.Archived);
        Assert.Empty(freeze.Enforced);
        Assert.Same(old, Assert.Single(StreamFreeze.Readable([old])));

        // Множина «заморожено» — ті самі погоджені (той самий об'єкт), як доти.
        IReadOnlySet<int> approved = new HashSet<int> { 202603 };
        Assert.Same(approved, freeze.With(approved));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Вікно_закрите_заморожує_місяці_власника_рівно_з_моменту_кінця_вікна()
    {
        var y2026 = Link(26, 2026, End2026) with { Enforced = true };
        var y2027 = Link(27, 2027, End2027) with { Enforced = true };

        var before = StreamFreeze.Of([y2026, y2027], End2026.AddTicks(-1));
        Assert.Empty(before.WindowClosed);
        Assert.Equal(24, before.Enforced.Count);

        var at = StreamFreeze.Of([y2026, y2027], End2026);
        Assert.Equal(Enumerable.Range(202601, 12), at.WindowClosed.Order());
        Assert.Empty(at.Archived);
        Assert.True(at.ByProject(202612));
        Assert.False(at.ByProject(202701));
        Assert.Equal([202503, 202601, 202612], at.With(new HashSet<int> { 202503 }).Where(k => k is 202503 or 202601 or 202612 or 202701).Order());

        // Кінець вікна не обчислено — вікно вважається відкритим.
        Assert.Empty(StreamFreeze.Of([y2026 with { WindowEndsAtUtc = null }], End2027).WindowClosed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Заморожує_лише_власник_місяця_під_новими_правилами()
    {
        // 2026 — старі правила (вікно закрите, але не заморожує); перетин 07.2026–06.2027 під новими: місяці з двома
        // прив'язками (07–12.2026) власника не мають, тож заморожені лише 01–06.2027.
        var old = Link(26, 2026, End2026);
        var overlapping = new CalcSubjectProjectLink(30, "P30", new DateOnly(2026, 7, 1), new DateOnly(2027, 6, 30), "Asia/Atyrau", 45, 0, 0, [])
        {
            Enforced = true,
            WindowEndsAtUtc = End2026,
        };

        var freeze = StreamFreeze.Of([old, overlapping], End2027);

        Assert.Equal(Enumerable.Range(202701, 6), freeze.WindowClosed.Order());
        Assert.Equal(freeze.WindowClosed.Order(), freeze.Enforced.Order());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Архівний_проєкт_під_новими_правилами_не_читається_а_його_місяці_розбіжностей_не_фіксують()
    {
        var archived = Link(26, 2026, End2026) with { Enforced = true, Archived = true };
        var open = Link(27, 2027, End2027) with { Enforced = true };

        var freeze = StreamFreeze.Of([archived, open], End2026.AddDays(1));

        Assert.Equal(Enumerable.Range(202601, 12), freeze.Archived.Order());
        Assert.Empty(freeze.WindowClosed);
        Assert.Same(open, Assert.Single(StreamFreeze.Readable([archived, open])));
        Assert.True(freeze.With(new HashSet<int>()).Contains(202612));
        Assert.Null(freeze.Classify("r", 202612, missing: false, approved: true));
        Assert.Null(freeze.Classify("r", 202612, missing: true, approved: false));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Розбіжність_називає_що_заморозило_місяць()
    {
        var closed = Link(26, 2026, End2026) with { Enforced = true };
        var open = Link(27, 2027, End2027) with { Enforced = true };
        var freeze = StreamFreeze.Of([closed, open], End2026);

        // Вікно закрите, не погоджено — розбіжність потоку «після закриття вікна».
        Assert.Equal(
            new CalcSubjectSyncConflict("r", 202606, StreamFreeze.ChangedAfterWindowReason) { StreamIssueKind = CalcSubjectIssue.SourceChangedAfterWindowKind },
            freeze.Classify("r", 202606, missing: false, approved: false));
        Assert.Equal(StreamFreeze.MissingAfterWindowReason, freeze.Classify("r", 202606, missing: true, approved: false)!.Reason);

        // Погоджено (хай і вікно закрите) — як доти «після погодження», під новими правилами ще й запис розбіжності потоку.
        Assert.Equal(
            new CalcSubjectSyncConflict("r", 202606, SyncPlan.ChangedAfterApprovalReason) { StreamIssueKind = CalcSubjectIssue.SourceChangedAfterApprovalKind },
            freeze.Classify("r", 202606, missing: false, approved: true));
        Assert.Equal(
            new CalcSubjectSyncConflict("r", 202703, SyncPlan.MissingAfterApprovalReason) { StreamIssueKind = CalcSubjectIssue.SourceChangedAfterApprovalKind },
            freeze.Classify("r", 202703, missing: true, approved: true));

        // Старі правила — рівно як доти: без запису розбіжності потоку.
        Assert.Equal(
            new CalcSubjectSyncConflict("r", 202606, SyncPlan.ChangedAfterApprovalReason),
            StreamFreeze.None.Classify("r", 202606, missing: false, approved: true));
    }

    private static CalcSubjectProjectLink Link(int id, int year, DateTime windowEndsAtUtc)
        => new(id, "P" + id, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), "Asia/Atyrau", 45, 0, 0, []) { WindowEndsAtUtc = windowEndsAtUtc };
}
