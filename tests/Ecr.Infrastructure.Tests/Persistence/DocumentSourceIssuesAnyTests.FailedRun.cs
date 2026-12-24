using Ecr.Application.Common;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class DocumentSourceIssuesAnyTests
{
    /// <summary>
    /// The source changes, the recalculation of the document is queued, the document is checked, and then the recalculation fails. The panel
    /// says that the numbers are from older source data; the list counts it too, or says "at least" - never an exact number that is too small.
    /// </summary>
    [Fact]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    [Trait("AC", "AC-D")]
    public async Task A_recalculation_that_fails_after_the_check_leaves_no_wrong_exact_number()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        await ChangeSourceRowAsync(w);
        var document = w.World.Land.DocumentId;
        var job = $"fr-{Guid.NewGuid():N}";
        var target = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>($"doc{document}-p{March}-auto");
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($$"""
                INSERT INTO itg.JobProgress
                    (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, DocumentId, TargetKey, Payload)
                VALUES ({{job}}, {{typeof(IRecalculationJob).FullName!}}, 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(),
                        {{document}}, {{target}}, N'{}')
                """);
        }

        // The check while the job waits: the only refusal is the one that ends by itself, and it is not counted.
        Assert.Equal([SourceCascadePendingCheck.OwnRecalculationMessageKey], await CheckAsync());

        await using (var db = sql.CreateContext())
        {
            await db.JobProgresses.Where(j => j.JobId == job).ExecuteUpdateAsync(u => u.SetProperty(j => j.State, "Failed"));
        }

        Assert.Equal(DraftKind, Assert.Single(await OutdatedAsync(w)).Kind);
        var (issues, atLeast) = await RowAsync();
        Assert.True(atLeast || issues == 1, $"the panel shows 1 issue, the list {issues}, at least: {atLeast}");

        async Task<List<string?>> CheckAsync()
        {
            await using var db = sql.CreateContext();
            var graph = DependencyGraphTestKit.Provider(db);
            var gate = new SourceCascadePendingGate(db, gateCache: null, graph);
            var found = await SheetMonthState.LiveGatesAsync(null, gate, document, March, CancellationToken.None);
            var counted = found!.Where(m => !SheetMonthState.IsShortLivedGate(m)).ToList();
            var note = await new DocumentSourceMonthGate(db, graph, pending: gate).CheckNoteAsync(document, March, CancellationToken.None);
            Assert.NotNull(note);
            await new ValidationResultStore(db).SaveAsync(
                new ValidationSummary(document, March, Approved.AddHours(5), counted.Count, 0, 0, System.Text.Json.JsonSerializer.Serialize(found))
                {
                    IssueCounts = CheckIssueCounts.Of(found!, new Dictionary<int, int>()) with { Source = note },
                },
                CancellationToken.None);
            await db.SaveChangesAsync();
            return [.. found!.Select(m => m.MessageKey)];
        }

        async Task<(int Issues, bool AtLeast)> RowAsync()
        {
            await using var db = sql.CreateContext();
            var project = w.World.Land.ProjectId;
            var page = await new DocumentStore(db, graph: DependencyGraphTestKit.Provider(db)).ListAsync(
                project, new PeriodKeyFilter(March), new DocumentListFilter(null, null), new CursorRequest(200), [project], CancellationToken.None);
            var row = page.Items.Single(i => i.Id == document);
            return (row.ErrorCount!.Value + row.WarningCount!.Value, row.IssuesAtLeast == true);
        }
    }
}
