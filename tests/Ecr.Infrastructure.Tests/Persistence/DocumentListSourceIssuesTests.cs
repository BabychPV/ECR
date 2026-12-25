// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListSourceIssuesTests.cs
using System.Reflection;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// doc-list-source-issue-kinds: a month of the source document that is not approved, or no source document at all, is counted in the
/// document list as in the Issues panel, from the source as it is now, also for a month that nobody checked.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "doc-list-source-issue-kinds")]
public sealed partial class DocumentListSourceIssuesTests(SqlServerFixture sql)
{
    private const int March = SourceIssueWorld.March;
    private static readonly DateTime T0 = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Approving_the_source_or_the_document_changes_the_number_at_once()
    {
        var w = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);
        Assert.Equal((1, false, 1), await RowAsync(w.Land, year: false));
        Assert.Equal((1, false, 1), await RowAsync(w.Land, year: true));
        Assert.Equal([ISourceIssueReader.SourceMonthNotApproved], await PanelAsync(w.Land));

        await using (var db = sql.CreateContext())
        {
            db.ValidationResults.Add(new ValidationResult(w.Land.DocumentId, March, T0, 0, 0, 0, "[]"));
            await db.SaveChangesAsync();
        }

        await SourceIssueWorld.AddStateAsync(sql, w.Source.DocumentId, w.Source.SheetDefId, March, T0, approvedAt: T0);
        Assert.Equal((0, false, 0), await RowAsync(w.Land, year: false));

        // The approved document no longer waits for its source, whatever happens to it.
        await SourceIssueWorld.AddStateAsync(sql, w.Land.DocumentId, w.Land.SheetDefId, March, T0, approvedAt: T0.AddHours(1));
        await using (var db = sql.CreateContext())
        {
            await db.ApprovalStates.Where(s => s.DocumentId == w.Source.DocumentId).ExecuteDeleteAsync();
        }

        Assert.Equal((0, false, 0), await RowAsync(w.Land, year: true));
        Assert.DoesNotContain(ISourceIssueReader.SourceMonthNotApproved, await PanelAsync(w.Land));
    }

    /// <summary>Another project of the same template keeps its own number.</summary>
    [Fact]
    public async Task A_project_without_a_source_document_is_counted_and_the_other_project_is_not()
    {
        var w = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        Assert.Null(await RowAsync(w.Land, year: true));

        var elsewhere = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: March);
        await Jobs.SourceDependencyWorld.MoveAsync(sql, w.Land.DocumentId, elsewhere.ProjectId);
        var land = w.Land with { ProjectId = elsewhere.ProjectId };

        Assert.Equal([ISourceIssueReader.SourceProjectMissing], await PanelAsync(land));
        Assert.Equal((1, false, 1), await RowAsync(land, year: true));
    }

    /// <summary>AC-P: many documents of the project cost as many commands as one, for the page and for the counter.</summary>
    [Fact]
    public async Task Commands_do_not_depend_on_the_number_of_documents()
    {
        var w = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.ApprovedOnly);

        // Documents made the same way on both sides: another kind of document may cost a command of its own. Each measurement follows
        // an unmeasured call: new documents change the revision of the dependency graph, by which the settings of the sources and the
        // texts of the methodologies are cached, so the first call after them reads those two again, however many documents there are.
        await AddDocumentsAsync(first: 0, count: 1);
        _ = await CommandsAsync(w.Land, documents: 2);
        var few = await CommandsAsync(w.Land, documents: 2);
        await AddDocumentsAsync(first: 1, count: 59);
        _ = await CommandsAsync(w.Land, documents: 61);
        var many = await CommandsAsync(w.Land, documents: 61);
        Assert.True(few == many, $"2 documents: {few}; 61 documents: {many}");

        async Task AddDocumentsAsync(int first, int count)
        {
            await using var db = sql.CreateContext();
            var more = Enumerable.Range(first, count).Select(i => new Document(w.Land.ProjectId, $"SRC{i:D2}{w.Land.DocumentId}", 1, T0)).ToList();
            db.Documents.AddRange(more);
            await db.SaveChangesAsync();
            var ids = more.Select(d => d.Id).ToList();
            var template = await db.Documents.Where(d => d.Id == w.Land.DocumentId).Select(d => d.TemplateId).SingleAsync();
            await db.Documents.Where(d => ids.Contains(d.Id)).ExecuteUpdateAsync(u => u.SetProperty(d => d.TemplateId, template));
        }
    }

    /// <summary>
    /// A new kind of source issue must be given a place in the list: counted now, a finding of the check, noted by the check, or
    /// shown by the mark of the row.
    /// </summary>
    [Fact]
    public void Every_kind_of_source_issue_has_its_place_in_the_list()
    {
        string[] now = [ISourceIssueReader.SourceMonthNotApproved, ISourceIssueReader.SourceProjectMissing];
        string[] finding = [ISourceIssueReader.SourceChangedAfterCalculation];
        string[] check = [ISourceIssueReader.SourceMonthEmpty, ISourceIssueReader.SourceStreamAmbiguous, ISourceIssueReader.SourceChangedInClosedMonth];
        string[] mark = [ISourceIssueReader.SourceChangedAfterApproval];

        var kinds = typeof(ISourceIssueReader).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

        Assert.Equal([.. now.Concat(finding).Concat(check).Concat(mark).Order(StringComparer.Ordinal)], kinds.Order(StringComparer.Ordinal).ToArray());
    }

    private async Task<string> CommandsAsync(TestDocument land, int documents)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        var graph = DependencyGraphTestKit.Provider(db);
        _ = await graph.GetAsync(CancellationToken.None);
        var costs = new List<int>();
        foreach (var year in new[] { false, true })
        {
            counter.Tally.Reset();
            var page = await PageAsync(new DocumentStore(db, graph: graph), land.ProjectId, year);
            costs.Add(counter.Tally.Snapshot().Total);
            Assert.Equal(documents, page.Items.Count(i => i.ErrorCount == 1));

            counter.Tally.Reset();
            Assert.Equal(documents, await WithIssuesAsync(new DocumentListSummaryStore(db, graph: graph), land.ProjectId, year));
            costs.Add(counter.Tally.Snapshot().Total);
        }

        return string.Join(", ", costs);
    }

    private async Task<List<string>> PanelAsync(TestDocument land)
    {
        await using var db = sql.CreateContext();
        return [.. (await new DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db))
            .ListSourceIssuesAsync(land.DocumentId, [March], CancellationToken.None)).Select(i => i.Kind)];
    }

    private async Task<(int Errors, bool AtLeast, int WithIssues)?> RowAsync(TestDocument land, bool year)
    {
        await using var db = sql.CreateContext();
        var graph = DependencyGraphTestKit.Provider(db);
        var row = (await PageAsync(new DocumentStore(db, graph: graph), land.ProjectId, year)).Items.Single(i => i.Id == land.DocumentId);
        var withIssues = await WithIssuesAsync(new DocumentListSummaryStore(db, graph: graph), land.ProjectId, year);
        return row.ErrorCount is { } errors ? (errors, row.IssuesAtLeast == true, withIssues) : null;
    }

    private static Task<PagedResult<DocumentSummary>> PageAsync(DocumentStore store, int project, bool year)
        => store.ListAsync(
            project, new PeriodKeyFilter(year ? null : March), new DocumentListFilter(null, null, Year: year ? March / 100 : null),
            new CursorRequest(200), [project], CancellationToken.None);

    private static async Task<int> WithIssuesAsync(DocumentListSummaryStore store, int project, bool year)
        => (year
            ? await store.SummarizeYearAsync(project, March / 100, [project], restrictions: null, currentUserId: null, CancellationToken.None)
            : await store.SummarizeAsync(project, March, [project], restrictions: null, currentUserId: null, CancellationToken.None)).WithIssues;
}
