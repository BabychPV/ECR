using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// P-1201-LIMITS (role-local-dates): межа доби строку ролі — місцева північ: пояс проєкту області, для ролі на всі проєкти —
/// пояс майданчика.
/// </summary>
/// <remarks>
/// ⛔ Мутації: <c>DateIn</c> без <c>ConvertTimeFromUtc</c> — червоні межі доби; <c>SiteZoneOf</c> з чернетками — червоний
/// «чернетка»; <c>EffectiveScope</c> повертає всю область — червоний «два пояси».
/// </remarks>
public sealed class RoleValidityCalendarTests
{
    private const string Atyrau = "Asia/Atyrau";
    private const string Kyiv = "Europe/Kyiv";

    private static RoleAssignment Role(string? from, string? to, params int[] projects)
    {
        var assignment = new RoleAssignment(1, 7, null);
        if (projects.Length > 0)
        {
            assignment.SetScope(RoleAssignmentScope.Create(projects));
        }

        assignment.SetValidity(Day(from), Day(to));
        return assignment;
    }

    private static DateOnly? Day(string? text)
        => text is null ? null : DateOnly.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime Utc(string text)
        => DateTime.SpecifyKind(DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

    private static RoleValidityCalendar At(string utc, params RoleValidityProject[] projects)
        => new(Utc(utc), projects);

    private static RoleValidityProject P(int id, string zone, ProjectStatus status = ProjectStatus.Active) => new(id, zone, status);

    /// <summary>AC-0: «до 05.12» — увесь день 05.12 за Казахстаном, а не до 05:00 06.12 (північ UTC).</summary>
    [Theory]
    [InlineData("2026-12-05T18:59:59", true)]
    [InlineData("2026-12-05T19:00:00", false)]
    [InlineData("2026-12-05T23:59:59", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public void До_0512_закінчується_опівночі_за_Казахстаном(string now, bool effective)
    {
        var calendar = At(now, P(10, Atyrau));

        Assert.Equal(effective, calendar.IsEffective(Role(null, "2026-12-05")));
        Assert.Equal(effective, calendar.IsEffective(Role(null, "2026-12-05", 10)));
        Assert.Equal(!effective, calendar.IsExpired(Role(null, "2026-12-05")));
        Assert.Equal(!effective, calendar.IsExpired(Role(null, "2026-12-05", 10)));
    }

    [Theory]
    [InlineData("2026-12-04T18:59:59", false)]
    [InlineData("2026-12-04T19:00:00", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public void З_0512_починається_опівночі_за_Казахстаном(string now, bool effective)
        => Assert.Equal(effective, At(now, P(10, Atyrau)).IsEffective(Role("2026-12-05", null, 10)));

    /// <summary>AC-1: літній час — північ Києва о 21:00 UTC влітку і о 22:00 UTC взимку.</summary>
    [Theory]
    [InlineData("2026-07-10", "2026-07-10T20:59:59", true)]
    [InlineData("2026-07-10", "2026-07-10T21:00:00", false)]
    [InlineData("2026-12-10", "2026-12-10T21:30:00", true)]
    [InlineData("2026-12-10", "2026-12-10T22:00:00", false)]
    [InlineData("2026-10-25", "2026-10-25T21:59:59", true)]
    [InlineData("2026-10-25", "2026-10-25T22:00:00", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public void Літній_час_за_поясом_проєкту(string to, string now, bool effective)
        => Assert.Equal(effective, At(now, P(10, Kyiv)).IsEffective(Role(null, to, 10)));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public void Область_з_двома_поясами_звужується_до_проєктів_де_доба_ще_триває()
    {
        // 19:30 UTC: в Атирау вже 06.12, у Києві ще 05.12.
        var calendar = At("2026-12-05T19:30:00", P(10, Atyrau), P(11, Kyiv));
        var role = Role(null, "2026-12-05", 10, 11);
        var scope = RoleAssignmentScope.TryParse(role.ScopeJson!)!;

        Assert.True(calendar.IsEffective(role));
        Assert.False(calendar.IsExpired(role));
        Assert.Equal([11], calendar.EffectiveScope(role, scope)!.ProjectIds);
        Assert.False(calendar.IsEffectiveIn(role, 10));
        Assert.True(calendar.IsEffectiveIn(role, 11));
        Assert.Equal([Atyrau, Kyiv], calendar.ZonesOf(role.ScopeJson));

        // Обидва ще в добі — область та сама; обидва минули — не діє ніде.
        Assert.Same(scope, At("2026-12-05T12:00:00", P(10, Atyrau), P(11, Kyiv)).EffectiveScope(role, scope));
        var after = At("2026-12-06T12:00:00", P(10, Atyrau), P(11, Kyiv));
        Assert.Null(after.EffectiveScope(role, scope));
        Assert.True(after.IsExpired(role));
    }

    /// <summary>Звужена область (аркуші, періоди) зберігає звуження.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public void Звуження_області_переживає_відсів_проєктів()
    {
        var role = new RoleAssignment(1, 7, null);
        role.SetScope(RoleAssignmentScope.Create([10, 11], ["S01"], new(202601), new(202603)));
        role.SetValidity(null, Day("2026-12-05"));

        var scope = At("2026-12-05T19:30:00", P(10, Atyrau), P(11, Kyiv))
            .EffectiveScope(role, RoleAssignmentScope.TryParse(role.ScopeJson!)!)!;

        Assert.Equal([11], scope.ProjectIds);
        Assert.Equal(["S01"], scope.SheetCodes);
        Assert.Equal(202603, scope.PeriodTo!.Value.Value);
    }

    /// <summary>Пояс майданчика: спільний для не чернеткових проєктів; чернетка не рахується; різні чи зіпсований — UTC.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public void Пояс_майданчика_спільний_інакше_UTC()
    {
        const string now = "2026-12-05T19:30:00";
        var role = Role(null, "2026-12-05");

        Assert.False(At(now, P(10, Atyrau), P(11, Kyiv, ProjectStatus.Draft)).IsEffective(role));
        Assert.True(At(now, P(10, Atyrau), P(11, Kyiv)).IsEffective(role));
        Assert.True(At(now).IsEffective(role));
        Assert.True(At(now, P(10, "Not/AZone")).IsEffective(role));
        Assert.Equal(RoleValidityCalendar.UtcZone, At(now, P(10, Atyrau), P(11, Kyiv)).SiteZoneId);

        // Проєкт області, якого вже немає, — доба майданчика.
        Assert.False(At(now, P(10, Atyrau)).IsEffective(Role(null, "2026-12-05", 99)));
    }

    /// <summary>Зіпсована область нічого не розширює: роль без проєктів, чинність — за майданчиком; безстрокова діє завжди.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public void Безстрокова_роль_діє_завжди()
    {
        var calendar = RoleValidityCalendar.Utc(Utc("2026-12-05T19:30:00"));

        Assert.True(calendar.IsEffective(Role(null, null)));
        Assert.True(calendar.IsEffective(Role(null, null, 10)));
        Assert.False(calendar.IsExpired(Role(null, null)));
        Assert.Equal([RoleValidityCalendar.UtcZone], calendar.ZonesOf(null));
    }
}