// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Sheets.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A month with one approved sheet and another one still open: the approved sheet keeps its numbers, so a source that changed since is
/// named in the panel and in the document list alike, and the list does not pay for it per document.
/// </summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    /// <remarks>Red before the fix: the panel is empty until the other sheet is approved too.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task A_changed_source_is_named_while_another_sheet_of_the_month_is_open()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await OpenSheetBesideAsync(w);
        Assert.Empty(await ListAsync(w.World.Land.DocumentId));
        Assert.Empty(await ListedAsync([w.World.Land.DocumentId]));

        await ChangeAsync(w.World.Source.DocumentId, w.BoundColumnId, Approved.AddHours(2));

        var issue = Assert.Single(await ListAsync(w.World.Land.DocumentId));
        Assert.Equal(ISourceIssueReader.SourceChangedAfterApproval, issue.Kind);
        Assert.Equal((Approved, Approved.AddHours(2)), (issue.ApprovedAt, issue.SourceChangedAt));
        Assert.Equal([March], (await ListedAsync([w.World.Land.DocumentId]))[w.World.Land.DocumentId]);
    }

    /// <summary>
    /// A sheet that was calculated apart from the month and approved holds the present numbers although the state of the month is an
    /// older one; the next change of the source is not in them.
    /// </summary>
    /// <remarks>Red before the fix at the last assertion; the first one holds the rule against marks that nobody can remove.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task An_approved_sheet_calculated_apart_is_judged_by_what_it_was_calculated_from()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await OpenSheetBesideAsync(w);
        await ChangeSourceRowAsync(w);
        await RecordApartAsync(w);

        Assert.Empty(await ListAsync(w.World.Land.DocumentId));

        await ChangeSourceRowAsync(w);
        var issue = Assert.Single(await ListAsync(w.World.Land.DocumentId));
        Assert.Equal((March, (DateTime?)Approved), (issue.PeriodKey, issue.ApprovedAt));
        Assert.Null(issue.SourceChangedAt); // no journal entry tells when
    }

    /// <remarks>Red before the fix: every document of the list is asked about with commands of its own.</remarks>
    [Fact]
    [Trait("Requirement", "sweep-B-1")]
    public async Task Six_partly_approved_documents_of_the_list_cost_the_commands_of_one()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        var other = await OpenSheetBesideAsync(w);
        var documents = new List<long> { w.World.Land.DocumentId };
        await using (var db = sql.CreateContext())
        {
            for (var k = 1; k < 6; k++)
            {
                var document = await AddConsumerAsync(db, w);
                await SourceIssueWorld.AddStateAsync(sql, document, w.World.Land.SheetDefId, March, Approved.AddHours(-1), Approved);
                await SourceIssueWorld.AddStateAsync(sql, document, other, March, Approved.AddHours(-1));
                documents.Add(document);
            }
        }

        await ChangeAsync(w.World.Source.DocumentId, w.BoundColumnId, Approved.AddHours(2));

        await CommandsAsync(documents); // compiles the queries and fills the caches
        var one = await CommandsAsync([documents[0]]);
        var six = await CommandsAsync(documents);

        Assert.True(
            six.Commands.Total <= one.Commands.Total,
            $"6 documents: {six.Commands.Total} commands, one: {one.Commands.Total}\n6: {six.Commands.Format()}\n1: {one.Commands.Format()}");
        Assert.Equal((1, 6), (one.Named, six.Named));

        async Task<(int Named, CommandTallySnapshot Commands)> CommandsAsync(IReadOnlyList<long> asked)
        {
            var counter = new DbCommandCounter();
            await using var db = sql.CreateContext(counter);
            var gate = new DocumentSourceMonthGate(db, await FrozenGraphAsync(db));
            counter.Tally.Reset();
            var named = await gate.ListSourceChangedPeriodsAsync(Asked(asked), CancellationToken.None);
            return (named.Count, counter.Tally.Snapshot());
        }
    }

    /// <summary>The run records that the first sheet of the consumer was calculated apart, from the source as it is now.</summary>
    private async Task RecordApartAsync(AnyWorld w)
    {
        await using var db = sql.CreateContext();
        var before = await db.CalculationRuns.Where(r => r.DocumentId == w.World.Land.DocumentId).Select(r => r.SourceStateJson).SingleAsync();
        var states = DocumentSourceIssues.WithSheets(before, await StatesAsync(db, w), [(w.World.Land.SheetDefId, null)]);
        Assert.NotEqual(before, states);
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = {states} WHERE DocumentId = {w.World.Land.DocumentId}");
    }

    /// <summary>A second sheet of the consumer, submitted and not approved.</summary>
    private async Task<int> OpenSheetBesideAsync(AnyWorld w)
    {
        var sheet = await SourceIssueWorld.AddSheetAsync(sql, w.World.Land);
        await SourceIssueWorld.AddStateAsync(sql, w.World.Land.DocumentId, sheet, March, Approved.AddHours(-1));
        return sheet;
    }

    private static Dictionary<long, IReadOnlyList<int>> Asked(IEnumerable<long> documents)
        => documents.ToDictionary(d => d, _ => (IReadOnlyList<int>)[March]);

    /// <summary>What the document list is told about the documents.</summary>
    private async Task<IReadOnlyDictionary<long, IReadOnlyList<int>>> ListedAsync(IReadOnlyList<long> documents)
    {
        await using var db = sql.CreateContext();
        var changed = await new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db))
            .ListSourceChangedPeriodsAsync(Asked(documents), CancellationToken.None);
        return changed.ToDictionary(d => d.Key, d => (IReadOnlyList<int>)[.. d.Value.Select(p => p.PeriodKey)]);
    }
}
