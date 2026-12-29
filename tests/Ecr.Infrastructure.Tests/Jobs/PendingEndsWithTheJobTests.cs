using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A submission is refused while a recalculation of its document waits or runs, and no longer than that: also when the job did not succeed.
/// </summary>
/// <remarks>Mutation: leave the state of a cancelled or failed job at "Running" in <see cref="DbJobQueue"/> - the refusal never ends.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F5")]
public sealed class PendingEndsWithTheJobTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const int Period = 202604;

    /// <summary>How the job ends.</summary>
    public enum Ending
    {
        /// <summary>A newer request takes its place: the submission waits for the newer one, not for both.</summary>
        Superseded,

        /// <summary>A person cancels it.</summary>
        Cancelled,

        /// <summary>It fails.</summary>
        Failed,
    }

    /// <summary>One job of the document, through the real queue.</summary>
    /// <param name="ending">How it ends.</param>
    [Theory]
    [InlineData(Ending.Superseded)]
    [InlineData(Ending.Cancelled)]
    [InlineData(Ending.Failed)]
    public async Task Nothing_is_pending_after_the_job_ended(Ending ending)
    {
        var document = 9_300_000_000L + Random.Shared.Next(1, int.MaxValue);
        var name = document.ToString(CultureInfo.InvariantCulture);
        var request = new JobEnqueueRequest(
            Code, JobLanes.Default, $$"""{"projectId":0,"documentId":{{name}},"periodKey":{{Period}}}""",
            DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>($"doc{name}-p{Period}-auto"), DocumentId: document);
        await using var host = NewHost();
        Assert.Null(await RefusalAsync(document));

        var first = (await host.Queue.EnqueueAsync(request, CancellationToken.None)).JobId;
        var claim = (await host.ClaimAsync())!.Claim;
        Assert.Equal(first, claim.JobId);
        Assert.Equal(SourceCascadePendingCheck.OwnRecalculationMessageKey, await RefusalAsync(document));

        switch (ending)
        {
            case Ending.Superseded:
                var second = (await host.Queue.EnqueueAsync(request with { SupersedeRunning = true }, CancellationToken.None)).JobId;
                Assert.NotEqual(first, second);
                Assert.True(await host.Queue.AcknowledgeCancelAsync(claim, CancellationToken.None));
                Assert.Equal(SourceCascadePendingCheck.OwnRecalculationMessageKey, await RefusalAsync(document));
                var newer = (await host.ClaimAsync())!.Claim;
                Assert.Equal(second, newer.JobId);
                Assert.True(await host.Queue.CompleteAsync(newer, CancellationToken.None));
                break;
            case Ending.Cancelled:
                Assert.Equal(CancelOutcome.CancelRequested, await host.Queue.RequestCancelAsync(first, CancellationToken.None));
                Assert.True(await host.Queue.AcknowledgeCancelAsync(claim, CancellationToken.None));
                break;
            default:
                Assert.True(await host.Queue.FailAsync(claim, "stopped", errorCode: null, CancellationToken.None));
                break;
        }

        Assert.Equal(ending == Ending.Failed ? "Failed" : "Cancelled", (await RowAsync(first))!.State);
        Assert.Null(await RefusalAsync(document));
    }

    /// <summary>The key of the refusal a submission would get because something is pending; <c>null</c> - none.</summary>
    private async Task<string?> RefusalAsync(long document)
    {
        await using var db = Sql.CreateContext();
        var refusal = await SourceCascadePendingCheck.FindForSubmissionAsync(
            new SourceCascadePendingGate(db), document, Period, outdated: false, "Submission", CancellationToken.None);
        return refusal is null ? null : refusal.Details!["messageKey"] as string;
    }
}
