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

    /// <summary>
    /// Огляд L #1295 (LOW): службовий набір нічних розкладів ставить прибирання розкладом вікна, решту — на 02:15.
    /// Мутація: повернути <c>NightlyCron</c> у постановку прибирання — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Нічні_розклади_ставлять_прибирання_за_вікном_а_не_на_02_15()
    {
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SupersededPurgeOptions.NightWindowKey] = "22:00-02:00" })
            .Build();

        await RecurringScheduleService.ScheduleNightlyMaintenanceAsync(scheduler, configuration, CancellationToken.None);

        var crons = scheduler.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.ScheduleAsync))
            .ToDictionary(c => c.GetMethodInfo().GetGenericArguments()[0], c => (string)c.GetArguments()[0]!);
        Assert.Equal(Options("22:00-02:00").NightWindowCron, crons[typeof(SupersededResultsSweepJob)]);
        Assert.Equal(RecurringScheduleService.NightlyCron, crons[typeof(ConsistencyCheckJob)]);
        Assert.Equal(RecurringScheduleService.NightlyCron, crons[typeof(PartitionCheckJob)]);
    }

    /// <summary>
    /// Огляд L #1295 (MED, D-562): вікно, що постачається, починається ПІСЛЯ нічного перерахунку (00:30) — спершу
    /// перерахунок, потім прибирання; перший тік — колишні 02:15. Мутація: повернути 01:00-05:00 — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Вікно_з_постачання_починається_після_нічного_перерахунку()
    {
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RepositoryRoot(), "src", "Ecr.Api", "appsettings.json"), optional: false)
            .Build();
        var options = SupersededPurgeOptions.Read(shipped);
        var recalc = new CronExpression(NightlyRecalculationScheduling.Cron) { TimeZone = TimeZoneInfo.Utc }
            .GetTimeAfter(new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero))!.Value.TimeOfDay;

        Assert.False(options.NightWindowInvalid);
        Assert.Equal(new TimeSpan(2, 15, 0), options.NightWindowStart);
        Assert.True(options.NightWindowStart > recalc + TimeSpan.FromHours(1));
    }

    /// <summary>
    /// Огляд L #1295 (LOW): початок вікна в UTC у годину, що повторюється при переході на зимовий час, — справжній
    /// (перше входження), а не різниця місцевих годинників, що «з'їдає» годину (бюджет ночі не бачив би проходу).
    /// Kyiv 25.10.2026: 04:00 (+03:00) → 03:00 (+02:00); вікно 02:15-05:00, тепер — друге 03:30 (01:30Z).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Початок_вікна_в_UTC_у_повторну_годину_переходу_часу()
    {
        var kyiv = TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv");
        var options = Options("02:15-05:00");

        var start = options.NightWindowStartUtc(new DateTime(2026, 10, 25, 1, 30, 0, DateTimeKind.Utc), kyiv);

        Assert.Equal(new DateTime(2026, 10, 24, 23, 15, 0, DateTimeKind.Utc), start);
        Assert.Null(options.NightWindowStartUtc(new DateTime(2026, 10, 25, 12, 0, 0, DateTimeKind.Utc), kyiv));

        // Сам початок у повторній годині (03:30 буває двічі): перше входження — 03:30 +03:00 = 00:30Z, а не 01:30Z.
        // Мутація: брати менше зміщення для початку — червоніє.
        Assert.Equal(
            new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc),
            Options("03:30-05:00").NightWindowStartUtc(new DateTime(2026, 10, 25, 2, 0, 0, DateTimeKind.Utc), kyiv));
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Корінь репозиторію (Ecr.sln) не знайдено.");
    }

    private static SupersededPurgeOptions Options(string window)
        => SupersededPurgeOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SupersededPurgeOptions.NightWindowKey] = window })
            .Build());
}
