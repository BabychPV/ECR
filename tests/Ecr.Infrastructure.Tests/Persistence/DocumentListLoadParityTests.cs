// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListLoadParityTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-doc-list-load: a list page shows each reader the same documents, sheets, states and names as before the change.
/// </summary>
/// <remarks>
/// The documents a reader sees are named by the test, not taken from the store. The rows are compared with
/// <see cref="DocumentListOldQuery"/>, a frozen copy of the queries that were replaced.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "perf-doc-list-load")]
public sealed class DocumentListLoadParityTests(SqlServerFixture sql)
{
    private const string EveryProject = "every project";
    private const string OneProject = "one project";
    private const string OwnerScoped = "owner scoped";
    private const string Handover = "handover participant";
    private const string HandoverDenied = "handover participant, one project denied";
    private const string RoleScope = "role limited to one sheet";
    private const string HiddenSheet = "hidden sheet, filter by owner";

    public static TheoryData<string, int?, int?> Readers()
    {
        var data = new TheoryData<string, int?, int?>();
        foreach (var reader in new[] { EveryProject, OneProject, OwnerScoped, Handover, HandoverDenied, RoleScope, HiddenSheet })
        {
            data.Add(reader, DocumentListLoadWorld.Before, null);
            data.Add(reader, DocumentListLoadWorld.After, null);
            data.Add(reader, null, 2026);
            data.Add(reader, null, null);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task Reader_gets_the_same_documents_in_the_same_order_with_the_same_rows(string reader, int? period, int? year)
    {
        var w = await DocumentListLoadWorld.CreateAsync(sql);
        var (filter, projects, expected) = Reader(w, reader);
        await using var db = sql.CreateContext();

        var items = await WalkAsync(db, period, filter with { Year = year }, projects, limit: 2);

        Assert.Equal(expected, items.Select(i => i.Id));
        Assert.Equal(
            await DocumentListOldQuery.DescribeAsync(db, expected, period, year),
            items.Select(DocumentListOldQuery.Describe));
    }

    /// <summary>
    /// The comparison above is worth something only if the world has the cases: this pins the interesting ones by value.
    /// </summary>
    [Fact]
    public async Task World_has_the_cases_the_parity_is_about()
    {
        var w = await DocumentListLoadWorld.CreateAsync(sql);
        await using var db = sql.CreateContext();
        var before = (await WalkAsync(db, DocumentListLoadWorld.Before, default, [w.ProjectP, w.ProjectQ], 50)).ToDictionary(i => i.Id);
        var after = (await WalkAsync(db, DocumentListLoadWorld.After, default, [w.ProjectP, w.ProjectQ], 50)).ToDictionary(i => i.Id);

        // Old period: B, A and its copy, no C; new period: C, A and its copy, no B.
        foreach (var id in new[] { w.Moved, w.NoTemplate })
        {
            Assert.Equal("B", before[id].Sheets![0].Code[..1]);
            Assert.DoesNotContain(before[id].Sheets!, s => s.Code[0] == 'C');
            Assert.Equal("C", after[id].Sheets![0].Code[..1]);
            Assert.DoesNotContain(after[id].Sheets!, s => s.Code[0] == 'B');
            Assert.Equal("PerMonthCopies", before[id].TemplateLayout);
            Assert.Equal("YearWithMonthColumns", after[id].TemplateLayout);
        }

        // The excluded sheet is in the composition and in the version of both periods, but never in the list.
        foreach (var id in new[] { w.Moved, w.NoTemplate, w.OtherOne })
        {
            Assert.True(await db.DocumentSheets.AnyAsync(s => s.DocumentId == id && !s.IsIncluded));
            Assert.DoesNotContain(before[id].Sheets!, s => s.Code[0] == 'E');
            Assert.DoesNotContain(after[id].Sheets!, s => s.Code[0] == 'E');
        }

        Assert.Equal(["Rejected", "Approved", "Submitted"], before[w.Moved].Sheets!.Select(s => s.State));
        Assert.Equal(["Draft", "Submitted", "Approved"], after[w.Moved].Sheets!.Select(s => s.State));
        Assert.StartsWith("Three ", before[w.Moved].ApproverDisplayName, StringComparison.Ordinal);
        Assert.StartsWith("Two ", before[w.Reopened].ApproverDisplayName, StringComparison.Ordinal);
        Assert.Null(before[w.OtherOne].ApproverDisplayName);
        Assert.Equal(("None", "Draft"), (before[w.NoApproval].WorkflowMode, before[w.NoApproval].Sheets!.Single().State));

        // No sheet of the document is in the version of the period: the composition stays as it is.
        Assert.Equal("Submitted", after[w.NotMoved].Sheets!.Single().State);
        Assert.Single(before[w.Reopened].Sheets!);
        Assert.Empty(before[w.Empty].Sheets!);
    }

    [Fact]
    public async Task Sorting_by_version_keeps_the_order_and_the_rows_across_pages()
    {
        var w = await DocumentListLoadWorld.CreateAsync(sql);
        await using var db = sql.CreateContext();
        long[] expected = [w.NoApproval, w.OtherOne, w.OtherTwo, w.Moved, w.NoTemplate, w.NotMoved, w.Reopened, w.Empty];

        var items = await WalkAsync(
            db, DocumentListLoadWorld.After, new DocumentListFilter(null, null, VersionSort: DocumentVersionSort.Ascending),
            [w.ProjectP, w.ProjectQ], limit: 3);

        Assert.Equal(expected, items.Select(i => i.Id));
        Assert.Equal(
            await DocumentListOldQuery.DescribeAsync(db, expected, DocumentListLoadWorld.After, null),
            items.OrderBy(i => i.Id).Select(DocumentListOldQuery.Describe));
    }

    /// <summary>
    /// The project has no pair for the template of a document, so no version exists for any period: the sheets stay as
    /// they are, the layout is the one of the project's current version and the version is empty.
    /// </summary>
    [Fact]
    public async Task Document_whose_template_has_no_version_in_the_project_keeps_its_row()
    {
        var w = await DocumentListLoadWorld.CreateAsync(sql);
        await using var db = sql.CreateContext();
        var foreignSheet = await db.DocumentSheets.Where(s => s.DocumentId == w.NotMoved).Select(s => s.SheetDefId).SingleAsync();
        var foreignTemplate = await db.Documents.Where(d => d.Id == w.NotMoved).Select(d => d.TemplateId).SingleAsync();
        var document = new Document(w.ProjectQ, $"NOPAIR{w.ProjectQ}", w.UserTwo, DocumentListLoadWorld.Now, foreignTemplate);
        document.IncludeSheet(foreignSheet);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        try
        {
            foreach (var (period, year) in new (int?, int?)[] { (DocumentListLoadWorld.After, null), (null, 2026) })
            {
                var row = (await WalkAsync(db, period, new DocumentListFilter(null, null, Year: year), [w.ProjectQ], 50))
                    .Single(i => i.Id == document.Id);

                // The only difference on purpose: the old row named the version of the project's main template.
                Assert.Null(row.TemplateVersion);
                Assert.Equal(
                    await DocumentListOldQuery.DescribeAsync(db, [document.Id], period, year),
                    [DocumentListOldQuery.Describe(row with { TemplateVersion = "1" })]);
                Assert.Equal("PerMonthCopies", row.TemplateLayout);
                Assert.Equal(period is null ? 0 : 1, row.Sheets!.Count);
            }
        }
        finally
        {
            // The database is shared, and the sorting by version looks at the documents of all projects.
            await db.DocumentSheets.Where(s => s.DocumentId == document.Id).ExecuteDeleteAsync();
            await db.Documents.Where(d => d.Id == document.Id).ExecuteDeleteAsync();
        }
    }

    /// <summary>AC-D: nothing between a workflow step and the next list request keeps the old state.</summary>
    [Fact]
    public async Task Submit_approve_and_reopen_show_at_once_in_the_list_the_card_and_the_counters()
    {
        var w = await DocumentListLoadWorld.CreateAsync(sql);
        const int Period = DocumentListLoadWorld.After;
        await using (var arrange = sql.CreateContext())
        {
            arrange.ApprovalStates.Add(new ApprovalState(w.Reopened, w.SheetA.New, Period));
            await arrange.SaveChangesAsync();
        }

        await ExpectAsync(DocumentStatus.Draft);
        await StepAsync(s => s.Submit(w.UserOne, DocumentListLoadWorld.Now));
        await ExpectAsync(DocumentStatus.Submitted);
        await StepAsync(s => s.Approve(w.UserTwo, DocumentListLoadWorld.Now.AddMinutes(1)));
        await ExpectAsync(DocumentStatus.Approved);
        await StepAsync(s => s.Reopen(w.UserTwo, "synthetic", DocumentListLoadWorld.Now.AddMinutes(2)));
        await ExpectAsync(null);

        async Task StepAsync(Action<ApprovalState> step)
        {
            await using var db = sql.CreateContext();
            step(await db.ApprovalStates.SingleAsync(
                s => s.DocumentId == w.Reopened && s.PeriodKey == Period && s.SheetDefId == w.SheetA.New));
            await db.SaveChangesAsync();
        }

        async Task ExpectAsync(DocumentStatus? status)
        {
            await using var db = sql.CreateContext();
            var stored = await db.ApprovalStates.AsNoTracking()
                .Where(s => s.DocumentId == w.Reopened && s.PeriodKey == Period).Select(s => s.Status).SingleAsync();
            Assert.Equal(status ?? stored, stored);
            Assert.True(status is not null || stored != DocumentStatus.Approved);

            var store = new DocumentStore(db);
            var row = (await WalkAsync(db, Period, default, [w.ProjectP], 50)).Single(i => i.Id == w.Reopened);
            var card = await store.FindAsync(w.Reopened, new PeriodKeyFilter(Period), CancellationToken.None);
            Assert.Equal(stored.ToString(), row.Sheets!.Single().State);
            Assert.Equal(stored.ToString(), card!.Sheets!.Single().State);

            // Counters: the number of approved sheets of the project equals the approved sheets shown by the list.
            var summary = await new DocumentListSummaryStore(db).SummarizeAsync(
                w.ProjectP, Period, [w.ProjectP], restrictions: null, currentUserId: null, CancellationToken.None);
            var shown = (await WalkAsync(db, Period, default, [w.ProjectP], 50))
                .Where(i => i.WorkflowMode != "None").SelectMany(i => i.Sheets!).ToList();
            Assert.Equal(shown.Count, summary.SheetsTotal);
            Assert.Equal(shown.Count(s => s.State == "Approved"), summary.SheetsApproved);
        }
    }

    private static (DocumentListFilter Filter, int[] Projects, long[] Expected) Reader(DocumentListLoadWorld w, string reader)
    {
        long[] p = [w.Moved, w.NoTemplate, w.NoApproval, w.NotMoved, w.Reopened, w.Empty];
        long[] q = [w.OtherOne, w.OtherTwo];
        var none = new DocumentListFilter(null, null);
        return reader switch
        {
            EveryProject => (none, [w.ProjectP, w.ProjectQ], [.. p, .. q]),
            OneProject => (none, [w.ProjectP], p),
            OwnerScoped => (none with { OwnedProjectIds = [w.ProjectQ], ReaderUserId = w.UserTwo }, [w.ProjectP], [.. p, w.OtherTwo]),
            Handover => (
                none with { Participation = new DocumentParticipationFilter(w.Participant, DocumentListLoadWorld.Now, []) },
                [], [w.Moved, w.OtherOne]),
            HandoverDenied => (
                none with { Participation = new DocumentParticipationFilter(w.Participant, DocumentListLoadWorld.Now, [w.ProjectP]) },
                [], [w.OtherOne]),

            // Sheet C is in two compositions of project P; the reader's own document there comes on top.
            RoleScope => (
                none with { RoleScope = new DocumentRoleScope([w.ProjectP], [(w.ProjectP, w.CodeC)], [w.ProjectP], w.UserTwo) },
                [w.ProjectP, w.ProjectQ], [w.Moved, w.NoTemplate, w.NotMoved, .. q]),

            // The owner is not named where a sheet is hidden, so such a document is not found by its owner.
            HiddenSheet => (
                none with { OwnerUserId = w.UserOne, HiddenSheetDefIds = [(w.ProjectP, w.SheetCNew)] },
                [w.ProjectP, w.ProjectQ], [w.NoApproval, w.Reopened, w.Empty, w.OtherOne]),
            _ => throw new ArgumentOutOfRangeException(nameof(reader), reader, null),
        };
    }

    /// <summary>All pages; every page but the last is full, so the reader's limits were applied before the page limit.</summary>
    private static async Task<List<DocumentSummary>> WalkAsync(
        EcrDbContext db, int? period, DocumentListFilter filter, int[] projects, int limit)
    {
        var items = new List<DocumentSummary>();
        string? cursor = null;
        do
        {
            var page = await new DocumentStore(db).ListAsync(
                null, new PeriodKeyFilter(period), filter, new CursorRequest(limit, cursor), projects, CancellationToken.None);
            Assert.True(page.NextCursor is null || page.Items.Count == limit, $"short page: {page.Items.Count} of {limit}");
            items.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return items;
    }
}
