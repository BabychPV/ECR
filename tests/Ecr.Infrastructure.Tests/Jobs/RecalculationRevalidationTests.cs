// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationRevalidationTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE (огляд MED-4b): після прогону — не перевірка в задачі перерахунку, а ОДНА задача
/// <see cref="IRevalidateDocumentJob"/> на (документ, місяць) зі злиттям; лише для місяців, що вже мають збережену перевірку.
/// </summary>
/// <remarks>
/// Мутації (локально): (1) ставити й місяць без збереженої перевірки — червоний; (2) ціль без місяця
/// (<c>RevalidateDocumentTarget.Of</c> → <c>doc{id}</c>) — червоний (дві різні цілі злились би).
/// </remarks>
public sealed class RecalculationRevalidationTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task MED4b_одна_задача_на_документ_і_місяць_лише_з_перевіркою()
    {
        var results = Substitute.For<IValidationResultStore>();
        results.GetLatestAsync(7, 202601, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(7, 202601, DateTime.UtcNow, 0, 0, 0, "[]"));
        results.GetLatestAsync(7, 202603, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(7, 202603, DateTime.UtcNow, 0, 0, 0, "[]"));
        var jobs = Substitute.For<IBackgroundJobScheduler>();

        var queued = await new RecalculationRevalidation(results, jobs, At(Now))
            .RevalidateAsync(new Dictionary<long, int[]> { [7] = [202603, 202601, 202602, 202601] }, CancellationToken.None);

        Assert.Equal(2, queued);
        await jobs.Received(1).EnqueueCoalescedAsync<IRevalidateDocumentJob>(
            "doc7-p202601-revalidate", Arg.Is<object?>(p => ((RevalidateDocumentRequest)p!).PeriodKey == 202601),
            Arg.Any<CancellationToken>(), null);
        await jobs.Received(1).EnqueueCoalescedAsync<IRevalidateDocumentJob>(
            "doc7-p202603-revalidate", Arg.Any<object?>(), Arg.Any<CancellationToken>(), null);
        await jobs.DidNotReceive().EnqueueCoalescedAsync<IRevalidateDocumentJob>(
            "doc7-p202602-revalidate", Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    private static readonly DateTime Now = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>F96: a check made while the month is recalculated cannot be exact, so it waits; not for ever, and not for what only a person ends.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F96")]
    [InlineData(CascadePendingReason.OwnRecalculation, 0, 2)]
    [InlineData(CascadePendingReason.SourceCascade, 7, 7)]
    [InlineData(CascadePendingReason.PublishedMethodology, 600, 15)]
    [InlineData(CascadePendingReason.SourceRefresh, 1199, 15)]
    [InlineData(CascadePendingReason.OwnRecalculation, 1200, null)]
    [InlineData(CascadePendingReason.None, 0, null)]
    [InlineData(CascadePendingReason.NotQueued, 0, null)]
    [InlineData(CascadePendingReason.NotQueuedOverdue, 0, null)]
    [InlineData(CascadePendingReason.OwnRecalculation, null, null)]
    public async Task A_check_waits_for_the_recalculation_of_its_month(CascadePendingReason reason, int? askedSecondsAgo, int? pause)
    {
        var gate = Substitute.For<ISourceCascadePendingGate>();
        gate.GetPendingReasonAsync(7, 202601, Arg.Any<CancellationToken>()).Returns(reason);
        DateTime? asked = askedSecondsAgo is { } ago ? Now.AddSeconds(-ago) : null;

        var shown = await new RevalidateDocumentJob(validate: null!, gate, At(Now))
            .PauseAsync(new RevalidateDocumentRequest(7, 202601, asked), CancellationToken.None);

        Assert.Equal(pause, (int?)shown?.TotalSeconds);
    }

    private static IClock At(DateTime now)
    {
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(now);
        return clock;
    }
}
