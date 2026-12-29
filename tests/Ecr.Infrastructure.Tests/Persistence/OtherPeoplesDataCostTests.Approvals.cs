// tests/Ecr.Infrastructure.Tests/Persistence/OtherPeoplesDataCostTests.Approvals.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class OtherPeoplesDataCostTests
{
    private static readonly int[] MonthsOf2025 = [.. Enumerable.Range(202501, 12)];

    /// <summary>"My tasks", the other half: ten sheets were sent back, the approved ones are of the past.</summary>
    [Fact]
    [Trait("Finding", "I01")]
    public async Task The_sheets_returned_to_me_do_not_cost_the_approved_ones()
    {
        await using var w = await WorldAsync();
        await StatesAsync(w, 10, (byte)DocumentStatus.Rejected, 1);
        await CompareAsync(
            w, "wf.ApprovalState", 100, 29_900, true,
            n => StatesAsync(w, n, (byte)DocumentStatus.Approved, 12),
            async () => Assert.Equal(10, (await new ApprovalQueueStore(w.Db).ListReturnedAsync(
                1, [w.Doc.ProjectId], requireIncludedSheet: false, after: null, take: 50, [], CancellationToken.None)).Count));
    }

    /// <summary>
    /// Whether the version of a month has approval is asked with every state and by every edit. It is one version, sought by its key, however many
    /// versions without approval the other templates have: 101 of them made 2,790 pages of 182.
    /// </summary>
    [Theory]
    [InlineData("states of the months")]
    [InlineData("months without approval")]
    [InlineData("edit of a sheet")]
    [InlineData("edit of several sheets")]
    [Trait("Finding", "F206")]
    public async Task The_months_of_a_document_do_not_cost_the_versions_without_approval(string question)
    {
        await using var w = await WorldAsync();
        await StatesAsync(w, 12, (byte)DocumentStatus.Approved, 12);
        var document = await w.Db.ApprovalStates.Where(a => a.Status == DocumentStatus.Approved).MaxAsync(a => a.DocumentId);
        var january = new PeriodKey(MonthsOf2025[0]);
        var had = 0;
        await CompareAsync(w, "cfg.TemplateVersion", 100, 300, true, AddVersionsAsync, AskAsync);

        async Task AddVersionsAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var version = new TemplateVersion(w.Doc.TemplateId, $"9.0.0.{++had}", 1, At);
                Assert.True(version.SetWorkflowMode(WorkflowMode.None));
                w.Db.TemplateVersions.Add(version);
            }

            await w.Db.SaveChangesAsync();
            w.Db.ChangeTracker.Clear();
        }

        async Task AskAsync()
        {
            switch (question)
            {
                case "states of the months":
                    var states = await new WorkflowStore(w.Db).GetSheetsForPeriodsAsync(document, MonthsOf2025, CancellationToken.None);
                    Assert.Equal(12, states.Values.Sum(s => s.Count));
                    w.Db.ChangeTracker.Clear();
                    break;
                case "months without approval":
                    Assert.Empty(await new DocumentStore(w.Db).GetWorkflowNonePeriodsAsync(w.Doc.DocumentId, [w.Doc.PeriodKey.Value], CancellationToken.None));
                    break;
                case "edit of a sheet":
                    var status = await new SheetEditGate(w.Db).EnterEditAsync(document, w.Doc.SheetDefId, january, CancellationToken.None);
                    Assert.Equal(DocumentStatus.Approved, status);
                    break;
                default:
                    var entry = Assert.Single(await new SheetEditGate(w.Db).EnterEditsAsync(
                        [new SheetEditTarget(document, january.Value, w.Doc.SheetDefId, null, w.Doc.TemplateVersionId)], CancellationToken.None));
                    Assert.Equal(DocumentStatus.Approved, entry.Status);
                    break;
            }
        }
    }

    /// <summary>The check before a move: the approved sheets of its project, among those of other projects, also when it has none.</summary>
    /// <param name="own">Approved months of the project.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [Trait("Finding", "F268")]
    public async Task The_approved_sheets_of_a_project_do_not_cost_those_of_other_projects(int own)
    {
        await using var w = await WorldAsync();
        if (own > 0)
        {
            await StatesAsync(w, own, (byte)DocumentStatus.Approved, 12);
        }

        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        await CompareAsync(
            w, "wf.ApprovalState", 100, 29_900, true,
            n => StatesAsync(w with { Doc = other }, n, (byte)DocumentStatus.Approved, 12),
            async () => Assert.Equal(own, (await ApprovedReadsMark.ApprovedOfProjectAsync(w.Db, w.Doc.ProjectId, CancellationToken.None)).Count));
    }

    /// <summary>
    /// The check before a move, as soon as a month is approved: which months of the project are out of date. Asked for the whole month, it read the runs and
    /// the results of every project, once for each month.
    /// </summary>
    /// <param name="table">What the other projects have more of; each of their runs has a result.</param>
    [Theory]
    [InlineData("calc.CalculationRun")]
    [InlineData("calc.CalculationResult")]
    [Trait("Finding", "F268")]
    public async Task The_months_of_a_project_out_of_date_do_not_cost_the_results_of_others(string table)
    {
        await using var w = await WorldAsync();
        var version = await OwnProjectRunAsync(w);
        await CompareAsync(
            w, table, 100, 19_900, true,
            n => ResultsOfOthersAsync(w, version, n),
            async () => Assert.DoesNotContain(
                await StaleResultsByIdsQuery.ProjectDocuments(w.Db, w.Doc.PeriodKey.Value, w.Doc.ProjectId).ToListAsync(),
                r => r.DocumentId != w.Doc.DocumentId));
    }

    /// <summary>
    /// The root of a year of one document that read the approved sheets of the whole database: an index that holds them all and begins with something
    /// else than the document. Which index the server takes is its guess, so there is none to guess wrongly.
    /// </summary>
    [Fact]
    [Trait("Finding", "I27")]
    public async Task No_index_leads_from_a_status_to_the_approved_sheets_of_all_documents()
    {
        await using var db = sql.CreateContext();
        var others = await db.Database.SqlQuery<string>($"""
            SELECT i.name AS Value
              FROM sys.indexes AS i
              JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id AND k.key_ordinal = 1
             WHERE i.object_id = OBJECT_ID(N'wf.ApprovalState') AND i.is_primary_key = 0 AND COL_NAME(k.object_id, k.column_id) <> N'DocumentId'
               AND ISNULL(i.filter_definition, N'') NOT LIKE N'%ApprovedBindingSetId% IS NULL%'
            """).ToListAsync();
        Assert.Empty(others);
    }
}
