using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// SRC-5: <see cref="QuartzJobScheduler.ShortestInterval"/> — найкоротший проміжок між спрацюваннями cron, на якому
/// стоїть нижня межа частоти синку потоку розрахунку (<c>CalcSubjectStreamService.MinSyncInterval</c>).
/// </summary>
/// <remarks>
/// Пояс — UTC: у локальному доба переходу на літній час має 23 год, і «щодня» дало б 23 год (це правильно, але
/// залежить від машини). Мутація: середній проміжок замість найкоротшого — червоніє рядок <c>* * 3 * * ?</c> (щосекунди лише о третій).
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class QuartzCronIntervalTests
{
    private static readonly DateTimeOffset From = new(2026, 12, 11, 10, 7, 13, TimeSpan.Zero);

    [Theory]
    [InlineData("* * * * * ?", 1)]
    [InlineData("0 * * * * ?", 60)]
    [InlineData("0 0/5 * * * ?", 300)]
    [InlineData("0 0/4 * * * ?", 240)]
    [InlineData("* * 3 * * ?", 1)]
    [InlineData("0 0,1 0 1 * ?", 60)]
    [InlineData("0 15 2 * * ?", 86400)]
    public void Найкоротший_проміжок_серед_найближчих_спрацювань(string cron, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), QuartzJobScheduler.ShortestInterval(cron, From, TimeZoneInfo.Utc));

    [Theory]
    [InlineData("")]
    [InlineData("15 2 * * *")]
    [InlineData("0 0 0 1 1 ? 2020")]
    public void Невалідний_чи_без_двох_спрацювань_null(string cron)
        => Assert.Null(QuartzJobScheduler.ShortestInterval(cron, From, TimeZoneInfo.Utc));
}
