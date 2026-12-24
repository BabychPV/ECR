// tests/Ecr.Application.Tests/Audit/SheetRecordsCountedBeforeTheLockTests.cs
using Ecr.Application.Audit;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Audit;

/// <summary>
/// fx-submitted-sheet-source-data: the records of the sheet are counted before its lock, and that count is taken over under the lock only
/// while nothing has been written into the document since.
/// </summary>
public sealed class SheetRecordsCountedBeforeTheLockTests
{
    private static readonly DateTime Submitted = new(2026, 5, 12, 9, 0, 0, DateTimeKind.Utc);
    private static readonly SubmittedSheetScope Scope = new(1, 2, 202605, null, default, [3], null);

    /// <summary>The list was read at 10 records of the document, 4 of them of the sheet.</summary>
    private static readonly string Seen = $"{Submitted.Ticks}-10-4-0-0";

    /// <summary>
    /// Another sheet has changed since the list, so the records were counted before the lock. Then, before the lock is taken, one more change
    /// arrives: of this sheet (refused, with the number and the state of now) or of another one (approved).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task A_change_between_the_count_and_the_lock_is_counted_again(bool ofThisSheet)
    {
        var store = new Journal { Document = 11, Sheet = 4 };
        var changes = Changes(store);
        var ahead = await changes.CountAheadAsync(Scope, Seen, CancellationToken.None);
        Assert.Equal(1, store.Counts);

        store.Document++;
        store.Sheet += ofThisSheet ? 1 : 0;
        var decision = () => changes.EnsureSeenAsync(Scope, State(), Seen, ahead, CancellationToken.None);

        if (ofThisSheet)
        {
            var refusal = await Assert.ThrowsAsync<ConcurrencyConflictException>(decision);
            Assert.Equal("1", refusal.Details!["count"]);
            Assert.Equal($"{Submitted.Ticks}-12-5-0-0", refusal.Details["seenChanges"]);
        }
        else
        {
            await decision();
        }

        Assert.Equal(2, store.Counts);
    }

    /// <summary>Nothing is written after the count: it is taken over, for a refusal and for an approval, and not repeated under the lock.</summary>
    [Theory]
    [InlineData(4, false)]
    [InlineData(6, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task A_count_that_still_holds_is_not_repeated_under_the_lock(int ofTheSheet, bool refused)
    {
        var store = new Journal { Document = 13, Sheet = ofTheSheet };
        var changes = Changes(store);
        var ahead = await changes.CountAheadAsync(Scope, Seen, CancellationToken.None);
        var decision = () => changes.EnsureSeenAsync(Scope, State(), Seen, ahead, CancellationToken.None);

        if (refused)
        {
            Assert.Equal("2", (await Assert.ThrowsAsync<ConcurrencyConflictException>(decision)).Details!["count"]);
        }
        else
        {
            await decision();
        }

        Assert.Equal(1, store.Counts);
    }

    /// <summary>A row without a value leaves no record of a cell: the journal of rows alone refuses the approval.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-permit-rows-year-locks")]
    public async Task A_new_row_without_a_value_refuses_the_approval()
    {
        var changes = Changes(new Journal { Document = 10, Sheet = 4, Rows = 1 });
        var ahead = await changes.CountAheadAsync(Scope, Seen, CancellationToken.None);

        var refusal = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => changes.EnsureSeenAsync(Scope, State(), Seen, ahead, CancellationToken.None));

        Assert.Equal("1", refusal.Details!["count"]);
        Assert.Equal($"{Submitted.Ticks}-10-4-0-1", refusal.Details["seenChanges"]);
    }

    private static SheetChangesSinceSubmission Changes(ISubmittedSheetChangeStore store)
        => new(null!, Substitute.For<IAccessDecisionService>(), Substitute.For<ICurrentUser>(), Substitute.For<IWorkflowStore>(), store);

    private static ApprovalState State()
    {
        var state = new ApprovalState(Scope.DocumentId, Scope.SheetDefId, Scope.PeriodKey);
        state.Submit(1, Submitted);
        return state;
    }

    /// <summary>A journal that grows when the test says so.</summary>
    private sealed class Journal : ISubmittedSheetChangeStore
    {
        public long Document { get; set; }

        public long Sheet { get; set; }

        public long Rows { get; set; }

        public int Counts { get; private set; }

        public Task<SubmittedSheetMark> ReadMarkAsync(SubmittedSheetScope scope, long knownResultNote, CancellationToken ct)
            => Task.FromResult(new SubmittedSheetMark(Document, 0, 0, 0, 0, Rows));

        public Task<long> CountRecordsAsync(SubmittedSheetScope scope, CancellationToken ct)
        {
            Counts++;
            return Task.FromResult(Sheet);
        }

        public Task<SubmittedSheetCells> ReadCellsAsync(
            SubmittedSheetScope scope, int take, int window, JournalPosition? after, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
