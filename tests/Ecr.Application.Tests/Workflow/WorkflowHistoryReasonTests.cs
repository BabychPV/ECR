using System.Text.Json;
using Ecr.Application.Audit;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>The reason of an approval names the sheets of other months; a month may stand on another version of the template.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "fx-old-number-of-other-month")]
public sealed class WorkflowHistoryReasonTests
{
    private const long DocumentId = 41;
    private const int UserId = 9;
    private const int Before = 202604;
    private const int Same = 202605;
    private const int Own = 202606;
    private static readonly DateTime At = new(2026, 6, 10, 8, 0, 0, DateTimeKind.Utc);

    private readonly SheetDef _report;
    private readonly SheetDef _renamed;
    private readonly SheetDef _former;
    private readonly SheetDef _removed;
    private readonly TemplateVersionSnapshot _all;
    private readonly IColumnPathMapper _paths = Substitute.For<IColumnPathMapper>();

    public WorkflowHistoryReasonTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _report = newer.Sheet("REPORT");
        newer.Table(_report, "R");
        _renamed = newer.Sheet("NEW_NAME");
        var table = newer.Table(_renamed, "T");
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        older.Table(older.Sheet("REPORT"), "R");
        _former = older.Sheet("OLD_NAME");
        var formerTable = older.Table(_former, "T");
        _removed = older.Sheet("REMOVED");
        older.Table(_removed, "X");
        var today = newer.Build();
        int[] one = [table.Id, formerTable.Id];
        _all = today with
        {
            Sheets = [.. today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Same, 2)],
            RenamedTables = one.ToDictionary(id => id, _ => (IReadOnlyList<int>)one),
        };
        _paths.TableLineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<int>> { [table.Id] = [table.Id, formerTable.Id], [formerTable.Id] = [table.Id, formerTable.Id] });
    }

    /// <summary>
    /// A change in a month of the former version is told by what the sheet was there: in the history of a month and in that of a year, of the document and of a
    /// sheet.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_change_of_another_month_is_told_by_the_sheet_of_that_month(bool year, bool ofSheet)
    {
        var open = await EntriesAsync(Reader(), year, ofSheet: ofSheet);
        var other = await EntriesAsync(Reader().Deny(ResourceKind.Sheet, _removed.Id), year, ofSheet: ofSheet);
        var closed = await EntriesAsync(Reader().Deny(ResourceKind.Sheet, _former.Id), year, ofSheet: ofSheet);

        Assert.Equal<(int?, bool)>([(Before, true), (Same, true)], open);
        Assert.Equal(open, other);
        Assert.Equal<(int?, bool)>([(null, false), (Same, true)], closed);
    }

    /// <summary>A sheet of a version that the project uses no more is found by its code; without one nothing is told of it.</summary>
    [Theory]
    [InlineData("NEW_NAME", 1)]
    [InlineData("GONE", 0)]
    public async Task A_sheet_of_a_version_no_longer_used_is_found_by_its_code(string code, int told)
    {
        const int noLongerUsed = 900;
        var reader = Reader().Deny(ResourceKind.Sheet, _removed.Id);

        var entries = await EntriesAsync(reader, year: false, [(noLongerUsed, code, Same)]);

        Assert.Equal(Enumerable.Repeat(((int?)Same, true), told), entries);
    }

    private static AccessBuilder Reader()
        => new AccessBuilder { UserId = UserId }.Permission("Document.View").Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);

    /// <summary>The entries of the reason: the month, and whether time and person are told; those without a month first.</summary>
    private async Task<IReadOnlyList<(int? Month, bool Told)>> EntriesAsync(
        AccessBuilder reader, bool year, IReadOnlyList<(int SheetDefId, string Code, int Month)>? changes = null, bool ofSheet = false)
    {
        changes ??= [(_renamed.Id, "NEW_NAME", Before), (_renamed.Id, "NEW_NAME", Same)];
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Sheet" });
        var reason = OutOfDateRecord.Write(new OutOfDateFacts("hash", OutOfDateFacts.Changed, At,
            [.. changes.Select(c => new OutOfDateChange(c.SheetDefId, c.Code, name, c.Month, At, "Editor", "UserEdit"))], [], [], 0));
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetHistoryAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<int>(), Arg.Any<CancellationToken>(), Arg.Any<long?>()).Returns([]);
        workflow.GetHistoryAsync(DocumentId, new PeriodKey(Own), Arg.Any<int>(), Arg.Any<CancellationToken>(), Arg.Any<long?>()).Returns(
        [
            new ApprovalEventRecord("REPORT", DocumentStatus.Submitted, DocumentStatus.Approved, ApprovalAction.Approve, 5, "Approver", At, reason, null),
        ]);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(reader.Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns((int?)AccessBuilder.ProjectId);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, _all));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, 2));
        router.RoutesComputedVersion(2).Returns(true);
        router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2026, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<int>)[Before, Same, Own]);
        var documents = Substitute.For<IDocumentStore>();
        documents.FindTemplateIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(3);
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSummary(DocumentId, AccessBuilder.ProjectId, "DOC", At, 1, new Dictionary<string, string>()));
        var timeline = Substitute.For<IProjectVersionTimeline>();
        timeline.VersionOfAsync(AccessBuilder.ProjectId, 3, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(2) == Before ? 1 : 2);

        var collection = new ServiceCollection();
        collection.AddEcrApplication();
        collection
            .AddSingleton(workflow).AddSingleton(access).AddSingleton(user).AddSingleton(router).AddSingleton(documents).AddSingleton(timeline).AddSingleton(_paths)
            .AddSingleton(new GetDocumentHandler(documents, access, user)).AddSingleton(new SheetActivityQuery(Substitute.For<IAuditReader>(), workflow));
        await using var services = collection.BuildServiceProvider();
        string?[] reasons = ofSheet
            ? [.. (await ActivatorUtilities.CreateInstance<GetSheetActivityHandler>(services).HandleAsync(
                DocumentId, _report.Id, Own, byUserId: null, includeSystem: false, limit: 0, cursor: null, CancellationToken.None, year)).Items.Select(i => i.Reason)]
            : [.. (await ActivatorUtilities.CreateInstance<GetWorkflowHistoryHandler>(services)
                .HandleAsync(DocumentId, Own, CancellationToken.None, year: year)).Select(e => e.Reason)];

        var told = Assert.Single(reasons)!;
        Assert.StartsWith("outOfDate={", told, StringComparison.Ordinal);
        using var record = JsonDocument.Parse(told["outOfDate=".Length..]);
        return
        [
            .. record.RootElement.GetProperty("s").EnumerateArray()
                .Select(e => (e.TryGetProperty("m", out var m) ? m.GetInt32() : (int?)null, e.TryGetProperty("at", out _) && e.TryGetProperty("by", out _)))
                .OrderBy(e => e.Item1),
        ];
    }
}
