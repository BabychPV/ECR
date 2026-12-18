// tests/Ecr.Infrastructure.Tests/Integration/OutboxPeriodicRetryTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Integration;

/// <summary>
/// fx-notify-outbox-retry (live 18.12): лист із <c>NextAttemptAt ≤ now</c> іде без нової події (AC-1), а лист, який
/// не доставити, не висить <c>Pending</c> вічно (AC-2). Той самий тест для будь-якого виду події (AC-U).
/// </summary>
[Collection("SqlServer")]
public sealed class OutboxPeriodicRetryTests(SqlServerFixture sql)
{
    private EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    public static TheoryData<string> Kinds => new()
    {
        "sheet.returned", "sheet.submitted", "edit.assigned", "maintenance.failures", "project.rollover.reminder", "any.other.kind",
    };

    private static INotificationSender Sender(bool configured, bool fails)
    {
        var sender = Substitute.For<INotificationSender>();
        sender.IsConfigured.Returns(configured);
        if (fails)
        {
            sender
                .SendAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<Task>(_ => throw new InvalidOperationException("SMTP недоступний"));
        }

        return sender;
    }

    private async Task<string> SeedAsync(string kind, DateTime now)
    {
        var code = $"{kind}.{Guid.NewGuid():N}";
        await using var setup = CreateContext();
        setup.NotificationOutbox.Add(new NotificationOutboxItem(code, "Тема", "Текст", "ops@example.local", now));
        await setup.SaveChangesAsync();
        return code;
    }

    private async Task<NotificationOutboxItem> LoadAsync(string code)
    {
        await using var verify = CreateContext();
        return await verify.NotificationOutbox.AsNoTracking().SingleAsync(n => n.EventCode == code);
    }

    private async Task DeleteAsync(string code)
    {
        await using var cleanup = CreateContext();
        await cleanup.NotificationOutbox.Where(n => n.EventCode == code).ExecuteDeleteAsync();
    }

    private async Task RetryJobAsync(string code, TestClock clock, INotificationSender sender, TimeSpan? expiry = null)
    {
        await using var db = CreateContext();
        var job = new OutboxRetryJob(new OutboxDispatcher(db, clock, sender, null, expiry));
        await job.ExecuteAsync(code, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-notify-outbox-retry")]
    public async Task Due_retry_is_sent_by_periodic_job_without_new_event(string kind)
    {
        var clock = new TestClock(new DateTime(2034, 6, 1, 7, 0, 0, DateTimeKind.Utc));
        var code = await SeedAsync(kind, clock.UtcNow);
        await using (var db = CreateContext())
        {
            await new OutboxDispatcher(db, clock, Sender(true, fails: true)).FlushAsync(code, CancellationToken.None);
        }

        Assert.Equal("Pending", (await LoadAsync(code)).State);

        clock.Advance(OutboxDispatcher.RetryDelay + TimeSpan.FromMinutes(1));
        await RetryJobAsync(code, clock, Sender(true, fails: false));

        var stored = await LoadAsync(code);
        Assert.Equal("Sent", stored.State);
        Assert.Equal(2, stored.Attempts);
        await DeleteAsync(code);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-notify-outbox-retry")]
    public async Task Retry_before_next_attempt_time_is_not_sent(string kind)
    {
        var clock = new TestClock(new DateTime(2034, 6, 2, 7, 0, 0, DateTimeKind.Utc));
        var code = await SeedAsync(kind, clock.UtcNow);
        await using (var db = CreateContext())
        {
            await new OutboxDispatcher(db, clock, Sender(true, fails: true)).FlushAsync(code, CancellationToken.None);
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        await RetryJobAsync(code, clock, Sender(true, fails: false));

        var stored = await LoadAsync(code);
        Assert.Equal("Pending", stored.State);
        Assert.Equal(1, stored.Attempts);
        await DeleteAsync(code);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-notify-outbox-retry")]
    public async Task Undeliverable_row_goes_terminal_with_reason_code_instead_of_pending_forever(string kind)
    {
        var expiry = TimeSpan.FromDays(3);
        var clock = new TestClock(new DateTime(2034, 6, 3, 7, 0, 0, DateTimeKind.Utc));
        var code = await SeedAsync(kind, clock.UtcNow);

        // Транспорт не налаштований: рядок чекає, але не вічно.
        clock.Advance(expiry - TimeSpan.FromHours(1));
        await RetryJobAsync(code, clock, Sender(false, fails: false), expiry);
        Assert.Equal("Pending", (await LoadAsync(code)).State);

        clock.Advance(TimeSpan.FromHours(2));
        await RetryJobAsync(code, clock, Sender(false, fails: false), expiry);

        var stored = await LoadAsync(code);
        Assert.Equal("Failed", stored.State);
        Assert.Contains("notify.delivery.expired", stored.Error, StringComparison.Ordinal);
        Assert.Null(stored.NextAttemptAt);
        await DeleteAsync(code);
    }

    [Theory]
    [InlineData(null, "0 0/1 * * * ?")]
    [InlineData("5", "0 0/5 * * * ?")]
    [InlineData("0", null)]
    [InlineData("abc", "0 0/1 * * * ?")]
    [InlineData("99", "0 0/1 * * * ?")]
    public void Interval_comes_from_settings_not_code(string? configured, string? expectedCron)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [OutboxRetryJob.IntervalMinutesKey] = configured })
            .Build();

        Assert.Equal(expectedCron, OutboxRetryJob.CronFrom(config));
    }

    private sealed class ReaderCounter : DbCommandInterceptor
    {
        public int Selects { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Selects++;
            return base.ReaderExecutingAsync(command, eventData, result, ct);
        }
    }

    /// <summary>AC-P: 1000 листів у черзі — пакет береться кількома запитами, а не по запиту на лист, і не вся черга.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-notify-outbox-retry")]
    public async Task Periodic_flush_claims_one_bounded_batch_with_constant_number_of_selects()
    {
        var created = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var clock = new TestClock(created.AddHours(1));
        var prefix = $"perf.{Guid.NewGuid():N}";
        await using (var setup = CreateContext())
        {
            setup.NotificationOutbox.AddRange(Enumerable.Range(0, 1000).Select(i =>
                new NotificationOutboxItem(prefix, "Тема", "Текст", "ops@example.local", created.AddSeconds(i))));
            await setup.SaveChangesAsync();
        }

        try
        {
            var counter = new ReaderCounter();
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
            var watch = Stopwatch.StartNew();
            var (sent, _) = await new OutboxDispatcher(db, clock, Sender(true, fails: false)).FlushAsync(prefix, CancellationToken.None);
            watch.Stop();

            Assert.Equal(OutboxDispatcher.MaxPerRun, sent);

            // Читання: кандидати, пакет, адресати, лічильник Pending — число НЕ залежить від довжини черги.
            Assert.True(counter.Selects <= 5, $"SELECT-ів за прогін: {counter.Selects}");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"прогін 200 з 1000 листів: {watch.Elapsed}");

            await using var verify = CreateContext();
            Assert.Equal(1000 - OutboxDispatcher.MaxPerRun, await verify.NotificationOutbox
                .CountAsync(n => n.EventCode == prefix && n.State == "Pending"));
            Console.WriteLine($"AC-P: SELECTs={counter.Selects}, sent={sent}, elapsed={watch.Elapsed.TotalMilliseconds:F0} ms");
        }
        finally
        {
            await using var cleanup = CreateContext();
            await cleanup.NotificationOutbox.Where(n => n.EventCode == prefix).ExecuteDeleteAsync();
        }
    }

    /// <summary>Не готові до повтору листи не захоплюються і не витісняють готовий: 300 попереду + 1 готовий.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-notify-outbox-retry")]
    public async Task Not_yet_due_rows_are_never_claimed_and_do_not_starve_a_due_row()
    {
        var clock = new TestClock(new DateTime(2034, 7, 1, 9, 0, 0, DateTimeKind.Utc));
        var code = $"starve.{Guid.NewGuid():N}";
        await using (var setup = CreateContext())
        {
            for (var i = 0; i < 300; i++)
            {
                var notDue = new NotificationOutboxItem(code, "Тема", "Текст", "ops@example.local", clock.UtcNow.AddHours(-2).AddSeconds(i));
                notDue.MarkFailed("x", OutboxDispatcher.MaxAttempts, clock.UtcNow.AddMinutes(30));
                setup.NotificationOutbox.Add(notDue);
            }

            setup.NotificationOutbox.Add(new NotificationOutboxItem(code, "Тема", "Текст", "ops@example.local", clock.UtcNow.AddMinutes(-1)));
            await setup.SaveChangesAsync();
        }

        try
        {
            var sender = Sender(true, fails: false);
            await using (var db = CreateContext())
            {
                var (sent, _) = await new OutboxDispatcher(db, clock, sender).FlushAsync(code, CancellationToken.None);
                Assert.Equal(1, sent);
            }

            await sender.Received(1).SendAsync(
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
            await using var verify = CreateContext();
            Assert.Equal(300, await verify.NotificationOutbox.CountAsync(n => n.EventCode == code && n.State == "Pending" && n.Attempts == 1));
            Assert.Equal(1, await verify.NotificationOutbox.CountAsync(n => n.EventCode == code && n.State == "Sent"));
        }
        finally
        {
            await using var cleanup = CreateContext();
            await cleanup.NotificationOutbox.Where(n => n.EventCode == code).ExecuteDeleteAsync();
        }
    }
}
