// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueLongDelayTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-delayed-job-overflow (b85, ECR-SYS-0500 на видаленні джерела): затримка постановки будь-якої довжини — дні,
/// місяці, рік — ставиться в чергу з <c>AvailableAt = SYSUTCDATETIME() + delay</c>, а не падає
/// <see cref="OverflowException"/> на <c>checked((int)delay.TotalMilliseconds)</c> (int — лише ~24,8 доби).
/// Те саме для повернення (<see cref="DbJobQueue.RequeueAsync"/>) і наступного кроку (<see cref="DbJobQueue.ContinueAsync"/>).
/// </summary>
/// <remarks>Мутаційні докази — в описі коміту.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DbJobQueueLongDelayTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(1);

    public static TheoryData<int> LongDelaysDays => new() { 25, 30, 400 };

    /// <summary>AC-0: кошик джерела — 30 діб (Sources:DeleteRetentionDays за замовчуванням), і довше.</summary>
    [Theory]
    [MemberData(nameof(LongDelaysDays))]
    public async Task Постановка_з_довгою_затримкою_ставить_AvailableAt_на_стільки_ж_уперед(int days)
    {
        var delay = TimeSpan.FromDays(days) + TimeSpan.FromMilliseconds(1234);
        var before = await DbNowAsync();

        var jobId = await EnqueueAsync(Target(), delay);

        await AssertAvailableAtAsync(jobId, before, delay);
    }

    /// <summary>AC-U: інший код задачі й без цілі — шлях постановки спільний для всіх задач.</summary>
    [Fact]
    public async Task Інша_задача_без_цілі_з_затримкою_у_рік_ставиться()
    {
        var delay = TimeSpan.FromDays(366);
        var before = await DbNowAsync();

        await using var host = NewHost();
        var jobId = (await host.Queue.EnqueueAsync(
            new JobEnqueueRequest("Ecr.Test.OtherLongDelayJob", JobLanes.Default, "{}", null, Delay: delay),
            CancellationToken.None)).JobId;

        await AssertAvailableAtAsync(jobId, before, delay);
        await using var other = NewHost();
        Assert.Null(await other.ClaimAsync());
    }

    [Fact]
    public async Task Злиття_з_ціллю_під_довгою_затримкою_не_падає_і_бере_раніший_момент()
    {
        var target = Target();
        var before = await DbNowAsync();
        var first = await EnqueueAsync(target, TimeSpan.FromDays(400));

        var second = await EnqueueAsync(target, TimeSpan.FromDays(30));

        Assert.Equal(first, second);
        await AssertAvailableAtAsync(first, before, TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task Повернення_в_чергу_з_затримкою_у_60_діб_не_падає()
    {
        await EnqueueAsync();
        await using var worker = NewHost();
        var claimed = await worker.ClaimAsync();
        Assert.NotNull(claimed);
        var before = await DbNowAsync();

        Assert.True(await worker.Queue.RequeueAsync(claimed.Claim, TimeSpan.FromDays(60), CancellationToken.None));

        await AssertAvailableAtAsync(claimed.Claim.JobId, before, TimeSpan.FromDays(60));
    }

    [Fact]
    public async Task Наступний_крок_з_затримкою_у_60_діб_не_падає()
    {
        await EnqueueAsync();
        await using var worker = NewHost();
        var claimed = await worker.ClaimAsync();
        Assert.NotNull(claimed);
        var before = await DbNowAsync();

        Assert.True(await worker.Queue.ContinueAsync(claimed.Claim, "{}", TimeSpan.FromDays(60), 0, CancellationToken.None));

        await AssertAvailableAtAsync(claimed.Claim.JobId, before, TimeSpan.FromDays(60));
    }

    /// <summary>Межа — явна помилка аргументу ще до бази, не 500 з переповнення і не «запарковано» (9999-12-31).</summary>
    [Fact]
    public async Task Затримка_понад_межу_черги_відбивається_явною_помилкою_аргументу()
    {
        await using var host = NewHost();

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.Queue.EnqueueAsync(
            Request(Target(), JobQueueLimits.MaxDelay + TimeSpan.FromMilliseconds(1)), CancellationToken.None));
        Assert.Contains("MaxDelay", ex.Message, StringComparison.Ordinal);

        var atLimit = await EnqueueAsync(Target(), JobQueueLimits.MaxDelay);
        Assert.NotNull(await RowAsync(atLimit));
    }

    private async Task AssertAvailableAtAsync(string jobId, DateTime before, TimeSpan delay)
    {
        var after = await DbNowAsync();
        var row = await RowAsync(jobId);
        Assert.NotNull(row);
        Assert.Equal("Queued", row.State);
        Assert.NotNull(row.AvailableAt);
        Assert.InRange(row.AvailableAt.Value, before + delay - Tolerance, after + delay + Tolerance);
    }

    private async Task<DateTime> DbNowAsync()
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT SYSUTCDATETIME();";
        return (DateTime)(await command.ExecuteScalarAsync())!;
    }
}
