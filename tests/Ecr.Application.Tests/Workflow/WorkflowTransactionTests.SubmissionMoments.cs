// tests/Ecr.Application.Tests/Workflow/WorkflowTransactionTests.SubmissionMoments.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>What the submissions of a document say about the age of its numbers: every part of the sheet counts, and the moment it was read.</summary>
public sealed partial class WorkflowTransactionTests
{
    /// <summary>A part that nobody has touched has no state row: the other one must not speak for it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-submission-moment")]
    public async Task Moments_of_a_sheet_need_its_original_and_its_copy(bool copyFirst)
    {
        var world = await ArrangeAsync().ConfigureAwait(true);
        var copyId = await AddSheetCopyAsync(world).ConfigureAwait(true);

        await SubmitStateAsync(world, copyFirst ? copyId : null, Now, readAt: null).ConfigureAwait(true);
        Assert.Empty(await MomentsAsync(world).ConfigureAwait(true));

        await SubmitStateAsync(world, copyFirst ? null : copyId, Now.AddMinutes(10), readAt: null).ConfigureAwait(true);
        var found = Assert.Single(await MomentsAsync(world).ConfigureAwait(true));
        Assert.Equal((world.SheetDefId, PeriodKeyValue), found.Key);
        Assert.Equal(new SubmissionMoments(Now, Now.AddMinutes(10)), found.Value);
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

    private async Task<IReadOnlyDictionary<(int SheetDefId, int PeriodKey), SubmissionMoments>> MomentsAsync(World world)
    {
        await using var db = CreateContext();
        return await new WorkflowStore(db)
            .GetSubmissionMomentsAsync(world.DocumentId, [PeriodKeyValue], CancellationToken.None).ConfigureAwait(false);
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
