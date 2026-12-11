using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-3, еталон legacy <c>*_Sync</c>): ID-звірка з запобіжниками, дельта за хешем, водяний знак.
/// </summary>
public sealed class SyncPlanTests
{
    private static readonly IReadOnlySet<int> NoneApproved = new HashSet<int>();

    private static CalcSubjectRowHead Head(string key, string eventId, int period = 202603, string hash = "h")
        => new(key, eventId, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), period, hash);

    private static CalcSubjectRowWrite Read(string key, string eventId, int period = 202603, string hash = "h", DateTime? modified = null)
        => new(key, eventId, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), period, null, modified, "{}", hash);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Звірка_видаляє_рядки_подій_яких_немає_в_джерелі()
    {
        var stored = new[] { Head("a", "E1"), Head("b", "E2"), Head("c", "E3"), Head("c2", "E3") };

        var plan = SyncPlan.Reconcile(["E1", "E2"], false, stored, NoneApproved);

        Assert.True(plan.Reconciled);
        Assert.Equal(["c", "c2"], plan.DeleteKeys);
        Assert.Empty(plan.Conflicts);
        Assert.Equal(0, plan.SkippedDeletes);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Звірка_ID_без_регістру()
    {
        var plan = SyncPlan.Reconcile(["e1"], false, [Head("a", "E1")], NoneApproved);

        Assert.Empty(plan.DeleteKeys);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Запобіжник_порожнє_джерело_нічого_не_видаляє()
    {
        var plan = SyncPlan.Reconcile([], false, [Head("a", "E1"), Head("b", "E2")], NoneApproved);

        Assert.False(plan.Reconciled);
        Assert.Empty(plan.DeleteKeys);
        Assert.Equal(2, plan.SkippedDeletes);
        Assert.Equal(SyncPlan.SourceEmptyReason, plan.SkipReason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Запобіжник_джерело_вдвічі_менше_за_наявне_нічого_не_видаляє()
    {
        var stored = Enumerable.Range(1, 5).Select(i => Head("k" + i, "E" + i)).ToArray();

        var tooSmall = SyncPlan.Reconcile(["E1", "E2"], false, stored, NoneApproved); // 2 × 2 < 5
        var boundary = SyncPlan.Reconcile(["E1", "E2", "E3"], false, stored, NoneApproved); // 3 × 2 ≥ 5

        Assert.Equal(SyncPlan.SourceTooSmallReason, tooSmall.SkipReason);
        Assert.Empty(tooSmall.DeleteKeys);
        Assert.Equal(3, tooSmall.SkippedDeletes);
        Assert.True(boundary.Reconciled);
        Assert.Equal(["k4", "k5"], boundary.DeleteKeys);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Запобіжник_обрізаний_перелік_ID_нічого_не_видаляє()
    {
        var plan = SyncPlan.Reconcile(["E1", "E2"], true, [Head("a", "E1"), Head("b", "E2"), Head("c", "E3")], NoneApproved);

        Assert.Equal(SyncPlan.SourceTruncatedReason, plan.SkipReason);
        Assert.Empty(plan.DeleteKeys);
        Assert.Equal(1, plan.SkippedDeletes);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Зникла_подія_погодженого_періоду_лише_проблема()
    {
        var stored = new[] { Head("a", "E1", 202602), Head("b", "E2", 202603), Head("c", "E3", 202603) };

        var plan = SyncPlan.Reconcile(["E3", "E4"], false, stored, new HashSet<int> { 202602 });

        Assert.Equal(["b"], plan.DeleteKeys);
        var conflict = Assert.Single(plan.Conflicts);
        Assert.Equal(("a", 202602, SyncPlan.MissingAfterApprovalReason), (conflict.RowKey, conflict.PeriodKey, conflict.Reason));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Дельта_пише_нове_й_змінене_пропускає_незмінне()
    {
        var stored = new Dictionary<string, CalcSubjectRowHead> { ["a"] = Head("a", "E1", hash: "h1"), ["b"] = Head("b", "E2", hash: "h2") };

        var delta = SyncPlan.Delta([Read("a", "E1", hash: "h1"), Read("b", "E2", hash: "NEW"), Read("c", "E3")], stored, NoneApproved);

        Assert.Equal(["b", "c"], delta.Upserts.Select(u => u.RowKey));
        Assert.Equal(1, delta.Unchanged);
        Assert.Empty(delta.Conflicts);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Дельта_у_погодженому_періоді_і_перенос_із_нього_лише_проблема()
    {
        var stored = new Dictionary<string, CalcSubjectRowHead> { ["a"] = Head("a", "E1", 202602, "h1") };
        var approved = new HashSet<int> { 202602 };

        var delta = SyncPlan.Delta([Read("a", "E1", 202603, "moved"), Read("n", "E9", 202602)], stored, approved);

        Assert.Empty(delta.Upserts);
        Assert.Equal([("a", 202602), ("n", 202602)], delta.Conflicts.Select(c => (c.RowKey, c.PeriodKey)));
    }

    /// <summary>
    /// ✎ fx-shadow-stream-binding (огляд #1123 MED2): рядок PI, записаний у колишній формі (UTC), у погодженому періоді — не
    /// проблема (джерело не змінилось); у відкритому — переписується в місцевий час; справжня зміна в погодженому — проблема.
    /// </summary>
    /// <remarks>Мутація: без порівняння з PreviousFormHash — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Лише_нова_форма_часу_в_погодженому_періоді_не_проблема()
    {
        var stored = new Dictionary<string, CalcSubjectRowHead>
        {
            ["a"] = Head("a", "E1", 202601, "utc-a"), ["o"] = Head("o", "E2", 202602, "utc-o"), ["x"] = Head("x", "E3", 202601, "utc-x"),
        };
        var approved = new HashSet<int> { 202601 };

        var delta = SyncPlan.Delta(
            [
                Read("a", "E1", 202601, "local-a") with { PreviousFormHash = "utc-a" },
                Read("o", "E2", 202602, "local-o") with { PreviousFormHash = "utc-o" },
                Read("x", "E3", 202601, "local-x2") with { PreviousFormHash = "utc-x2" },
            ],
            stored,
            approved);

        Assert.Equal(["o"], delta.Upserts.Select(u => u.RowKey));
        Assert.Equal(1, delta.Unchanged);
        Assert.Equal(["x"], delta.Conflicts.Select(c => c.RowKey));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Водяний_знак_найбільший_і_не_назад()
    {
        var t1 = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddHours(5);

        Assert.Equal(t2, SyncPlan.Watermark(null, [Read("a", "E", modified: t1), Read("b", "E", modified: t2), Read("c", "E")]));
        Assert.Equal(t2, SyncPlan.Watermark(t2, [Read("a", "E", modified: t1)]));
        Assert.Equal(t1, SyncPlan.Watermark(t1, []));
        Assert.Null(SyncPlan.Watermark(null, [Read("a", "E")]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Рядок_спільний_для_двох_інтервалів_не_видаляється_якщо_запобіжник_спрацював_хоч_в_одному()
    {
        // review HIGH-1: інтервали проєктів перекриваються; у першому джерело порожнє (запобіжник), у другому подія E1
        // зникла. Рядок E1 належить обом — запобіжник першого інтервалу має перемогти видалення з другого.
        var stored = new[] { Head("x", "E1"), Head("y", "E2"), Head("z", "E3") };
        var a = new SyncInterval(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc));
        var b = new SyncInterval(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc));

        var plan = SyncPlan.ReconcileIntervals([new IntervalIds(a, [], false), new IntervalIds(b, ["E2", "E3"], false)], stored, NoneApproved);

        Assert.Empty(plan.DeleteKeys);
        Assert.Equal(3, plan.SkippedDeletes);
        Assert.False(plan.Reconciled);
    }
}
