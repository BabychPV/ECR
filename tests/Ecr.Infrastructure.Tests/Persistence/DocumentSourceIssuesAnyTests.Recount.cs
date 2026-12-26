// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Recount.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The source or the results change after the check of a draft month: the document list counts the numbers from older source data as the
/// Issues panel shows them now.
/// </summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    [Fact]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    public async Task List_counts_a_draft_with_older_numbers_anew_after_the_source_and_after_the_recalculation()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        await EndJobsAsync();
        await CheckOwnAsync(w);
        Assert.Equal(new DocumentIssueCount(0, 0), await CountAsync(w));

        await ChangeSourceRowAsync(w);
        Assert.Equal(DraftKind, Assert.Single(await OutdatedAsync(w)).Kind);
        Assert.Equal(new DocumentIssueCount(1, 0), await CountAsync(w));

        // The check has it among its findings; then the document is recalculated, and the finding is taken off, not counted twice.
        await CheckOwnAsync(w);
        Assert.Equal(new DocumentIssueCount(1, 0), await CountAsync(w));
        await ChangeSourceRowAsync(w);
        Assert.Equal(new DocumentIssueCount(1, 0), await CountAsync(w));
        await RecordCurrentStateAsync(w);
        Assert.Empty(await OutdatedAsync(w));
        Assert.Equal(new DocumentIssueCount(0, 0), await CountAsync(w));
    }

    /// <summary>The month is closed for good: the panel shows the older numbers as a warning, and so does the list.</summary>
    [Fact]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    public async Task List_counts_a_closed_month_with_older_numbers_as_a_warning()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        await EndJobsAsync();
        await CheckOwnAsync(w);
        await ChangeSourceRowAsync(w);

        var land = w.World.Land;
        var periods = Substitute.For<IPeriodStore>();
        periods.FindProjectRecalculationWindowAsync(land.ProjectId, Arg.Any<CancellationToken>()).Returns(RecalculationWindowState.Ended);
        periods.FindPeriodStatesOfDocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), March, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, PeriodState?> { [land.DocumentId] = PeriodState.Closed });

        Assert.Equal(new DocumentIssueCount(0, 1), await CountAsync(w, periods));
    }

    /// <summary>A recalculation waits, maybe the one that will renew the numbers: the panel shows nothing yet, the list says «at least».</summary>
    [Fact]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    public async Task List_says_at_least_while_a_recalculation_waits()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        await EndJobsAsync();
        await CheckOwnAsync(w);
        await ChangeSourceRowAsync(w);
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($$"""
                INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, DocumentId, Payload)
                VALUES ({{$"rc-{Guid.NewGuid():N}"}}, {{typeof(IRecalculationJob).FullName!}}, 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(),
                        SYSUTCDATETIME(), SYSUTCDATETIME(), {{w.World.Land.DocumentId}}, N'{}')
                """);
        }

        var waiting = await CountAsync(w);
        await EndJobsAsync();
        Assert.Equal(new DocumentIssueCount(0, 0, AtLeast: true), waiting);
        Assert.Equal(new DocumentIssueCount(1, 0), await CountAsync(w));
    }

    /// <summary>Jobs left in the shared database by other tests are not part of the question.</summary>
    private async Task EndJobsAsync()
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET [State] = N'Cancelled' WHERE [State] IN (N'Queued', N'Running')");
    }

    private async Task CheckOwnAsync(AnyWorld w)
    {
        var document = w.World.Land.DocumentId;
        await using var db = sql.CreateContext();
        var graph = DependencyGraphTestKit.Provider(db);
        var gate = new SourceCascadePendingGate(db, gateCache: null, graph);
        var found = await SheetMonthState.LiveGatesAsync(null, gate, document, March, CancellationToken.None);
        var note = await new DocumentSourceMonthGate(db, graph, pending: gate).CheckNoteAsync(document, March, CancellationToken.None);
        Assert.NotNull(note);
        await new ValidationResultStore(db).SaveAsync(
            new ValidationSummary(document, March, DateTime.UtcNow, found!.Count, 0, 0, System.Text.Json.JsonSerializer.Serialize(found))
            {
                IssueCounts = CheckIssueCounts.Of(found!, new Dictionary<int, int>(), note),
            },
            CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task<DocumentIssueCount> CountAsync(AnyWorld w, IPeriodStore? periods = null)
    {
        await using var db = sql.CreateContext();
        var counts = await DocumentIssueCounts.OfDocumentsAsync(
            db, exclusion: null, Notes(db, periods), [w.World.Land.DocumentId], IssueMonths.Month(March), CancellationToken.None);
        return counts[w.World.Land.DocumentId];
    }

    private static DocumentSourceNotes Notes(EcrDbContext db, IPeriodStore? periods)
    {
        var graph = DependencyGraphTestKit.Provider(db);
        return new(db, graph, mentions: null)
        {
            Recount = new SourceNotesRecount(
                db, graph, new SourceEmptyMonths(db, graph, Substitute.For<ICalculationResultStore>(), cache: null), periods),
        };
    }
}
