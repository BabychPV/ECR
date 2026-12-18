// tests/Ecr.Infrastructure.Tests/Integration/OutboxPeriodicRetryTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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

    private async Task RetryJobAsync(TestClock clock, INotificationSender sender, TimeSpan? expiry = null)
    {
        await using var db = CreateContext();
        var job = new OutboxRetryJob(new OutboxDispatcher(db, clock, sender, null, expiry));
        await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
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
        await RetryJobAsync(clock, Sender(true, fails: false));

        var stored = await LoadAsync(code);
        Assert.Equal("Sent", stored.State);
        Assert.Equal(2, stored.Attempts);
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
        await RetryJobAsync(clock, Sender(true, fails: false));

        var stored = await LoadAsync(code);
        Assert.Equal("Pending", stored.State);
        Assert.Equal(1, stored.Attempts);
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
        await RetryJobAsync(clock, Sender(false, fails: false), expiry);
        Assert.Equal("Pending", (await LoadAsync(code)).State);

        clock.Advance(TimeSpan.FromHours(2));
        await RetryJobAsync(clock, Sender(false, fails: false), expiry);

        var stored = await LoadAsync(code);
        Assert.Equal("Failed", stored.State);
        Assert.Contains("notify.delivery.expired", stored.Error, StringComparison.Ordinal);
        Assert.Null(stored.NextAttemptAt);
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
}
