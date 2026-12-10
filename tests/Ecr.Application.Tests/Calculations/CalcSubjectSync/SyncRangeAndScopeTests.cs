using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1 (людина 10.12, ПОСТІЙНО): діапазон синку = обʼєднання періодів привʼязаних проєктів (пояс проєкту,
/// пільговий строк після кінця, зміщення звʼязку); проєкт бачить рядки свого періоду, що проходять його фільтр.
/// </summary>
public sealed class SyncRangeAndScopeTests
{
    private const string Tokyo = "Asia/Tokyo";

    private static CalcSubjectProjectLink Link(
        int id, DateOnly start, DateOnly end, string zone = "UTC", int grace = 0, short before = 0, short after = 0,
        params CalcSubjectRuleInfo[] filter)
        => new(id, "P" + id, start, end, zone, grace, before, after, filter);

    private static DateTime Utc(int y, int m, int d, int h = 0) => new(y, m, d, h, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Діапазон_проєкту_це_його_період_до_першого_дня_після_кінця()
    {
        var range = SyncRange.Of(Link(1, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)));

        Assert.Equal(Utc(2026, 1, 1), range.FromUtc);
        Assert.Equal(Utc(2027, 1, 1), range.ToUtc);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Межа_місяця_в_поясі_проєкту_переводиться_в_UTC()
    {
        // Лютий у Токіо (UTC+9): 1 лютого 00:00 місцевого = 31 січня 15:00 UTC.
        var range = SyncRange.Of(Link(1, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28), Tokyo));

        Assert.Equal(Utc(2026, 1, 31, 15), range.FromUtc);
        Assert.Equal(Utc(2026, 2, 28, 15), range.ToUtc);
        Assert.True(range.Contains(Utc(2026, 1, 31, 15)));
        Assert.False(range.Contains(Utc(2026, 1, 31, 14)));
        Assert.False(range.Contains(Utc(2026, 2, 28, 15)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Пільговий_строк_проєкту_і_зміщення_звʼязку_розширюють_діапазон()
    {
        var range = SyncRange.Of(Link(1, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), grace: 30, before: 5, after: 2));

        Assert.Equal(Utc(2025, 12, 27), range.FromUtc);
        Assert.Equal(Utc(2027, 2, 2), range.ToUtc); // 1 січня + 30 + 2
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Обʼєднання_зливає_перекриті_й_суміжні_та_лишає_розрізнені()
    {
        var union = SyncRange.Union(
        [
            Link(3, new DateOnly(2028, 1, 1), new DateOnly(2028, 12, 31)),
            Link(1, new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31)),
            Link(2, new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30)), // суміжний із 2025
            Link(4, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31)), // усередині 2026
        ]);

        Assert.Equal(2, union.Count);
        Assert.Equal(new SyncInterval(Utc(2025, 1, 1), Utc(2026, 7, 1)), union[0]);
        Assert.Equal(new SyncInterval(Utc(2028, 1, 1), Utc(2029, 1, 1)), union[1]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Зміна_періоду_проєкту_чи_новий_проєкт_змінює_діапазон_і_підпис()
    {
        var before = SyncRange.Signature(SyncRange.Union([Link(1, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31))]));
        var widened = SyncRange.Signature(SyncRange.Union([Link(1, new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 31))]));
        var added = SyncRange.Signature(SyncRange.Union(
        [
            Link(1, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)),
            Link(2, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)),
        ]));
        var same = SyncRange.Signature(SyncRange.Union([Link(1, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31))]));

        Assert.NotEqual(before, widened);
        Assert.NotEqual(before, added);
        Assert.Equal(before, same);
        Assert.Equal(string.Empty, SyncRange.Signature(SyncRange.Union([])));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Один_рядок_видно_у_двох_проєктах()
    {
        var links = new[]
        {
            Link(1, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)),
            Link(2, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31)),
        };

        var projects = ProjectScope.ProjectsOf(null, Utc(2026, 3, 10), Values(("Field", "A")), links);

        Assert.Equal([1, 2], projects);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Фільтр_обʼєкта_звʼязку_відсіює_рядок_лише_для_свого_проєкту()
    {
        var links = new[]
        {
            Link(1, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), filter: new CalcSubjectRuleInfo(0, "Field", CalcSubjectRuleOp.Equals, "North")),
            Link(2, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)),
            Link(3, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
                filter: [new CalcSubjectRuleInfo(0, "Field", CalcSubjectRuleOp.StartsWith, "So"), new CalcSubjectRuleInfo(1, "Unit", CalcSubjectRuleOp.IsEmpty, null)]),
        };

        Assert.Equal([2, 3], ProjectScope.ProjectsOf(null, Utc(2026, 5, 1), Values(("Field", "South"), ("Unit", null)), links));
        Assert.Equal([2], ProjectScope.ProjectsOf(null, Utc(2026, 5, 1), Values(("Field", "South"), ("Unit", "U1")), links));
        Assert.Equal([1, 2], ProjectScope.ProjectsOf(null, Utc(2026, 5, 1), Values(("field", "north")), links));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Рядок_поза_всіма_проєктами_не_належить_жодному()
    {
        var links = new[] { Link(1, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)) };

        Assert.Empty(ProjectScope.ProjectsOf(null, Utc(2025, 12, 31, 23), Values(), links));
        Assert.Empty(ProjectScope.ProjectsOf(new DateTime(2027, 1, 1), Utc(2026, 12, 1), Values(), links));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Дата_рядка_без_колонки_дати_береться_в_поясі_проєкту()
    {
        var feb = new[] { Link(1, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28), Tokyo) };

        // 31 січня 16:00 UTC — це вже 1 лютого в Токіо.
        Assert.Equal([1], ProjectScope.ProjectsOf(null, Utc(2026, 1, 31, 16), Values(), feb));
        Assert.Empty(ProjectScope.ProjectsOf(null, Utc(2026, 1, 31, 14), Values(), feb));
    }

    private static Dictionary<string, object?> Values(params (string Name, object? Value)[] values)
        => RowUnpacker.Lookup(values.Select(v => new KeyValuePair<string, object?>(v.Name, v.Value)));
}
