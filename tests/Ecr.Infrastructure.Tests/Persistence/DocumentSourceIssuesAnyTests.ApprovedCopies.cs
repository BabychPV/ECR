// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.ApprovedCopies.cs
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>An approved copy of a sheet keeps its numbers as an approved original does, so a source that changed since is named for it too.</summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    /// <remarks>Red before the repair: only approvals of originals are read, and the month has nothing approved.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task A_changed_source_is_named_for_an_approved_copy_beside_an_open_original()
    {
        var w = await ArrangeAsync();
        var land = w.World.Land;
        var original = await ApproveLandAsync(w);
        await SourceIssueWorld.AddCopyStateAsync(sql, land.DocumentId, land.SheetDefId, March, Approved.AddHours(-1), Approved);
        await SourceIssueWorld.ReopenAsync(sql, original, Approved.AddHours(1));
        Assert.Empty(await ListAsync(land.DocumentId));
        Assert.Empty(await ListedAsync([land.DocumentId]));

        await ChangeAsync(w.World.Source.DocumentId, w.BoundColumnId, Approved.AddHours(2));

        await AssertCopyNamedAsync(w);
    }

    /// <summary>
    /// The original was calculated anew from the changed source and approved again; the copy still holds the numbers of its own approval.
    /// </summary>
    /// <remarks>Red before the repair: the original is up to date, and nobody asks about the copy.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task An_approved_copy_with_older_numbers_is_named_beside_an_original_approved_again()
    {
        var w = await ArrangeAsync();
        var land = w.World.Land;
        await ApproveLandAsync(w);
        await SourceIssueWorld.AddCopyStateAsync(sql, land.DocumentId, land.SheetDefId, March, Approved.AddHours(-1), Approved);

        await ChangeSourceRowAsync(w);
        await RecordApartAsync(w); // the original only

        await AssertCopyNamedAsync(w);
    }

    /// <summary>A copy that is still open has nothing to reopen: the row stays about the approved month, as without a copy.</summary>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task An_open_copy_does_not_change_the_row_of_an_approved_month()
    {
        var w = await ArrangeAsync();
        var land = w.World.Land;
        await ApproveLandAsync(w);
        await SourceIssueWorld.AddCopyStateAsync(sql, land.DocumentId, land.SheetDefId, March, Approved.AddHours(-1));

        await ChangeAsync(w.World.Source.DocumentId, w.BoundColumnId, Approved.AddHours(2));

        Assert.Null(Assert.Single(await ListAsync(land.DocumentId)).ApprovedSheets);
    }

    /// <summary>The panel names the sheet of the copy once, and the document list marks the month.</summary>
    private async Task AssertCopyNamedAsync(AnyWorld w)
    {
        var land = w.World.Land;
        var issue = Assert.Single(await ListAsync(land.DocumentId));
        Assert.Equal((ISourceIssueReader.SourceChangedAfterApproval, (DateTime?)Approved), (issue.Kind, issue.ApprovedAt));
        Assert.Equal([land.SheetDefId], issue.ApprovedSheets?.Select(s => s.SheetDefId));
        Assert.Equal([March], (await ListedAsync([land.DocumentId]))[land.DocumentId]);
    }
}
