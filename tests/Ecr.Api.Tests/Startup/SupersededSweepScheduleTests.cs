// tests/Ecr.Api.Tests/Startup/SupersededSweepScheduleTests.cs
using Ecr.Api.Startup;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Quartz;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-calc-purge-schedule (live 17.12, b82): нічне прибирання прогонів стояло на жорсткому cron 02:15, а видаляти має право
/// лише у <c>Calculations:SupersededPurge:NightWindow</c>. Ніч, коли служба не працювала о 02:15 (вікно стенда), не
/// повторювалась у вікні — наздоганяння на старті о 06:28 лише лічило (<c>outsideWindow</c>); вікно, що не містить 02:15
/// (напр. <c>22:00-02:00</c>), не видаляло б ніколи. Правило: розклад виводиться з вікна — тік на початку вікна і далі
/// щогодини, поки вікно триває, у ТОМУ Ж поясі, що й перевірка вікна (пояс сервера), для будь-якого вікна й поясу.
/// </summary>
/// <remarks>
/// Мутації (AC-R): <c>NightWindowCron</c> = колишній жорсткий 02:15 — червоніють обидва тести (вікна без 02:15);
/// годину тіку не за вікном (зсув на +1) — червоніє «Кожен_тік_у_вікні…».
/// </remarks>
[Trait("Requirement", "fx-calc-purge-schedule")]
public sealed class SupersededSweepScheduleTests
{
    public static TheoryData<string, string> WindowsAndZones()
    {
        var data = new TheoryData<string, string>();
        foreach (var window in new[] { "01:00-05:00", "22:00-02:00", "23:30-00:30", "02:30-04:00", "00:00-23:00" })
        {
            foreach (var zone in new[] { "UTC", "Europe/Kyiv", "Asia/Almaty", "America/Los_Angeles", "Australia/Lord_Howe" })
            {
                data.Add(window, zone);
            }
        }

        return data;
    }

    /// <summary>AC-0/AC-U: кожен тік — усередині вікна, і кожна ніч року має хоч один тік, у будь-якому поясі.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [MemberData(nameof(WindowsAndZones))]
    public void Кожен_тік_у_вікні_і_щоночі_хоч_один_тік(string window, string zoneId)
    {
        var options = Options(window);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var cron = new CronExpression(options.NightWindowCron) { TimeZone = zone };

        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var nights = new HashSet<DateTime>();
        for (var at = cron.GetTimeAfter(from); at is { } fire && fire < to; at = cron.GetTimeAfter(fire))
        {
            var local = TimeZoneInfo.ConvertTime(fire, zone).DateTime;

            // Тік, що випав на «дірку» переходу на літній час, Quartz зсуває вперед на величину переходу — такий може
            // вийти за кінець вікна (задача лише лічить: перевірка вікна в ній); решта ночі має свої тіки у вікні.
            var shift = zone.GetUtcOffset(fire) - zone.GetUtcOffset(fire.AddDays(-1));
            var shiftedOutOfGap = shift > TimeSpan.Zero && zone.IsInvalidTime(local - shift);
            Assert.True(
                shiftedOutOfGap || options.InNightWindow(local.TimeOfDay),
                $"{window} у {zoneId}: тік {fire:u} (місцевий {local:yyyy-MM-dd HH:mm}) поза вікном; cron «{options.NightWindowCron}».");
            if (options.InNightWindow(local.TimeOfDay))
            {
                nights.Add((local - options.NightWindowStart).Date);
            }
        }

        // Ночі, вікна яких повністю всередині року (перша/остання — на межі вибірки).
        for (var night = new DateTime(2026, 1, 2); night < new DateTime(2026, 12, 30); night = night.AddDays(1))
        {
            Assert.True(
                nights.Contains(night),
                $"{window} у {zoneId}: ніч {night:yyyy-MM-dd} без жодного тіку; cron «{options.NightWindowCron}».");
        }
    }

    /// <summary>AC-0: служба ставить прибирання розкладом, виведеним із налаштованого вікна, а не жорстким 02:15.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData("01:00-05:00")]
    [InlineData("22:00-02:00")]
    [InlineData("03:30-04:30")]
    public async Task Розклад_прибирання_виводиться_з_налаштованого_вікна(string window)
    {
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SupersededPurgeOptions.NightWindowKey] = window })
            .Build();

        await RecurringScheduleService.ScheduleSupersededSweepAsync(scheduler, configuration, CancellationToken.None);

        var call = Assert.Single(scheduler.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.ScheduleAsync));
        Assert.Equal(typeof(SupersededResultsSweepJob), call.GetMethodInfo().GetGenericArguments()[0]);
        var expression = (string)call.GetArguments()[0]!;

        // Пояс тригера Quartz без явного поясу — пояс сервера; той самий, що в перевірці вікна задачі.
        var options = Options(window);
        var cron = new CronExpression(expression) { TimeZone = TimeZoneInfo.Local };
        var at = cron.GetTimeAfter(new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero));
        for (var i = 0; i < 60 && at is { } fire; i++, at = cron.GetTimeAfter(fire))
        {
            var local = TimeZoneInfo.ConvertTime(fire, TimeZoneInfo.Local).TimeOfDay;
            Assert.True(options.InNightWindow(local), $"{window}: тік о {local} поза вікном (cron «{expression}»).");
        }
    }

    private static SupersededPurgeOptions Options(string window)
        => SupersededPurgeOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SupersededPurgeOptions.NightWindowKey] = window })
            .Build());
}
