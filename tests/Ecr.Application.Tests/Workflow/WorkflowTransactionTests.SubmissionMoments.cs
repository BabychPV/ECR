// tests/Ecr.Application.Tests/Workflow/WorkflowTransactionTests.SubmissionMoments.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>What the submissions of a document say about the age of its numbers: whose submission counts, and the moment it was read.</summary>
public sealed partial class WorkflowTransactionTests
{
    /// <summary>For the other sheets the original counts, for the copy that asks its own submission, and neither speaks for the other.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-submission-moment")]
    public async Task Moments_are_those_of_the_original_and_for_a_copy_that_asks_its_own()
    {
        var world = await ArrangeAsync().ConfigureAwait(true);
        var copyId = await AddSheetCopyAsync(world).ConfigureAwait(true);

        await SubmitStateAsync(world, copyId, Now, Now.AddSeconds(-3)).ConfigureAwait(true);
        Assert.Empty(await MomentsAsync(world).ConfigureAwait(true));
        var own = Assert.Single(await MomentsAsync(world, copyId).ConfigureAwait(true));
        Assert.Equal((world.SheetDefId, PeriodKeyValue), own.Key);
        Assert.Equal(new SubmissionMoments(Now.AddSeconds(-3), Now), own.Value);

        await SubmitStateAsync(world, sheetCopyId: null, Now.AddMinutes(10), readAt: null).ConfigureAwait(true);
        var later = Now.AddMinutes(10);
        Assert.Equal(new SubmissionMoments(later, later), Assert.Single(await MomentsAsync(world).ConfigureAwait(true)).Value);
        Assert.Equal(own.Value, Assert.Single(await MomentsAsync(world, copyId).ConfigureAwait(true)).Value);

        // The copy is approved, its original is not.
        await using (var db = CreateContext())
        {
            db.ApprovalStates.Single(s => s.DocumentId == world.DocumentId && s.SheetCopyId == copyId).Approve(UserId, later);
            _ = await db.SaveChangesAsync().ConfigureAwait(true);
        }

        Assert.Equal(own.Value with { Approved = true }, Assert.Single(await MomentsAsync(world, copyId).ConfigureAwait(true)).Value);
        Assert.False(Assert.Single(await MomentsAsync(world).ConfigureAwait(true)).Value.Approved);
    }

    /// <summary>The moment before the calculation is a fact of the snapshot of this submission; an older snapshot does not lend its own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-submission-moment")]
    public async Task Moment_of_the_calculation_comes_from_the_snapshot_of_the_same_submission()
    {
        var world = await ArrangeAsync().ConfigureAwait(true);
        await SnapshotAsync(world, sheetCopyId: null, Now.AddDays(-1), Now.AddDays(-1).AddSeconds(-9)).ConfigureAwait(true);

        await SubmitStateAsync(world, sheetCopyId: null, Now, Now.AddSeconds(-8)).ConfigureAwait(true);

        Assert.Equal(
            new SubmissionMoments(Now.AddSeconds(-8), Now),
            Assert.Single(await MomentsAsync(world).ConfigureAwait(true)).Value);
    }

    private async Task<IReadOnlyDictionary<(int SheetDefId, int PeriodKey), SubmissionMoments>> MomentsAsync(
        World world, long? readerCopyId = null)
    {
        await using var db = CreateContext();
        return await new WorkflowStore(db)
            .GetSubmissionMomentsAsync(world.DocumentId, [PeriodKeyValue], CancellationToken.None, readerCopyId).ConfigureAwait(false);
    }

    private async Task SubmitStateAsync(World world, long? sheetCopyId, DateTime submittedAt, DateTime? readAt)
    {
        if (readAt is not null)
        {
            await SnapshotAsync(world, sheetCopyId, submittedAt, readAt.Value).ConfigureAwait(false);
        }

        await using var db = CreateContext();
        var state = new ApprovalState(world.DocumentId, world.SheetDefId, PeriodKeyValue, sheetCopyId);
        state.Submit(UserId, submittedAt);
        db.ApprovalStates.Add(state);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task SnapshotAsync(World world, long? sheetCopyId, DateTime submittedAt, DateTime readAt)
    {
        await using var db = CreateContext();
        _ = await new WorkflowStore(db).SaveSnapshotAsync(
            new SubmissionSnapshotRecord(
                world.DocumentId, world.SheetDefId, PeriodKeyValue, world.TemplateVersionId, null, null, null, "{}",
                new string('a', 64), submittedAt, UserId, sheetCopyId, readAt),
            CancellationToken.None).ConfigureAwait(false);
    }
}
