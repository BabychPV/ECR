using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Projects.Archive;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ restore-tails (П9, нічна перевірка): вікно повернутого з архіву проєкту на момент нічного повернення — щонайменше до
/// моменту повернення + 7 днів; закоротке запитане вікно продовжується мінімально (останній день — день повернення + 7).
/// </summary>
/// <remarks>
/// Мутації (не запускались — лише код): без <c>return null</c> для досить довгого вікна — червоний «Досить_довге…»; крок
/// пошуку від <c>MaxOffsetDays</c> донизу / «+1» зайвий — червоні «Мінімальне…» (зміщення не найменше).
/// </remarks>
[Trait("Requirement", "project-window")]
public sealed class UnarchiveWindowRecheckTests
{
    private static readonly ProjectWindowFacts Utc2026 = new(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), null, "UTC");

    [Fact]
    public void Досить_довге_запитане_вікно_лишається_як_є()
    {
        // 31.12.2026 + 400 днів = 04.02.2028 — далеко за 10.03.2027 + 7.
        Assert.Null(UnarchiveWindowRecheck.Decide(Utc2026, 400, 45, new DateTime(2027, 3, 10, 4, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Вікно_рівно_до_межі_ще_досить_довге()
    {
        // 75 днів: останній день 16.03.2027, кінець 17.03 00:00 UTC; повернення 10.03 00:00 — межа 17.03 00:00, не раніше.
        Assert.Null(UnarchiveWindowRecheck.Decide(Utc2026, 75, 45, new DateTime(2027, 3, 10, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData(60, 4, 76)] // 04:00 — останній день 17.03 (16.03 закінчився б 17.03 00:00 < 17.03 04:00)
    [InlineData(60, 0, 75)] // рівно опівночі — досить 16.03 (кінець 17.03 00:00 = межа)
    [InlineData(0, 4, 76)] // нульове зміщення — те саме
    public void Мінімальне_продовження_до_дня_повернення_плюс_7(int requested, int hour, int expected)
    {
        var at = new DateTime(2027, 3, 10, hour, 0, 0, DateTimeKind.Utc);

        var extension = UnarchiveWindowRecheck.Decide(Utc2026, requested, 45, at);

        Assert.NotNull(extension);
        Assert.Equal(((int?)requested, expected, at.AddDays(7)), (extension.RequestedOffsetDays, extension.OffsetDays, extension.MinEndsAtUtc));
        AssertMinimal(Utc2026, extension);
    }

    [Fact]
    public void Як_у_системі_теж_продовжується_і_стає_власним_числом()
    {
        // Системні 45 днів: 14.02.2027 — уже минуло.
        var extension = UnarchiveWindowRecheck.Decide(Utc2026, null, 45, new DateTime(2027, 3, 10, 4, 0, 0, DateTimeKind.Utc));

        Assert.NotNull(extension);
        Assert.Null(extension.RequestedOffsetDays);
        Assert.Equal(76, extension.OffsetDays);
    }

    [Fact]
    public void Пояс_майданчика_межа_рахується_за_його_опівніччю()
    {
        // Asia/Atyrau (UTC+5): повернення 10.03 22:00 UTC (11.03 03:00 місцевого) → межа 17.03 22:00 UTC = 18.03 03:00
        // місцевого; останній день 18.03 (кінець 18.03 19:00 UTC), 17.03 закінчився б 17.03 19:00 UTC — мало.
        var facts = Utc2026 with { TimeZoneId = "Asia/Atyrau" };

        var extension = UnarchiveWindowRecheck.Decide(facts, 10, 45, new DateTime(2027, 3, 10, 22, 0, 0, DateTimeKind.Utc));

        Assert.NotNull(extension);
        Assert.Equal(77, extension.OffsetDays);
        AssertMinimal(facts, extension);
    }

    [Fact]
    public void Продовжене_вікно_проходить_ту_саму_перевірку_що_й_кнопка()
    {
        var at = new DateTime(2027, 6, 1, 4, 0, 0, DateTimeKind.Utc);
        var extension = UnarchiveWindowRecheck.Decide(Utc2026, 30, 45, at)!;

        var window = ProjectWindowResolver.Instance.Resolve(Utc2026 with { WindowOffsetDays = extension.OffsetDays }, 45);

        Assert.False(window.EndsAtUtc < at + ProjectUnarchiving.MinWindowAhead);
        Assert.Equal(new DateOnly(2027, 6, 8), window.Grace.LastDay);
    }

    private static void AssertMinimal(ProjectWindowFacts facts, UnarchiveWindowExtension extension)
    {
        var resolver = ProjectWindowResolver.Instance;
        Assert.True(resolver.Resolve(facts with { WindowOffsetDays = extension.OffsetDays }, 45).EndsAtUtc >= extension.MinEndsAtUtc);
        Assert.True(resolver.Resolve(facts with { WindowOffsetDays = extension.OffsetDays - 1 }, 45).EndsAtUtc < extension.MinEndsAtUtc);
    }
}
