using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using NamedMonths = Ecr.Application.Documents.NamedMonths;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// The answers about a document follow the months of the role, as the grid does: the comparison of two versions, the refusals to delete
/// a document or a copy of a sheet, and the lists of months.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait("Requirement", "pc2-role-months")]
public sealed partial class AnswersFollowRoleMonthsTests
{
    private const long DocumentId = 41;
    private const long VersionId = 7;
    private const int Reader = 9;
    private const int May = 202605;
    private const int June = 202606;

    private readonly SheetDef _sheet;
    private readonly ColumnDef _first;
    private readonly ColumnDef _second;
    private readonly TemplateVersionSnapshot _snapshot;

    public AnswersFollowRoleMonthsTests()
    {
        var template = new TemplateBuilder();
        _sheet = template.Sheet("S");
        var table = template.Table(_sheet, "T");
        _first = template.Column(table, "FIRST");
        _second = template.Column(table, "SECOND");
        _snapshot = template.Build();
    }

    /// <summary>One role reads the project, another one closes the second column in May only.</summary>
    [Theory]
    [InlineData(May, "FIRST")]
    [InlineData(June, "FIRST, SECOND")]
    public async Task A_comparison_shows_the_columns_the_role_sees_in_that_month(int month, string expected)
    {
        var basis = new AccessBuilder { UserId = Reader }
            .Permission(CompareDocumentVersionsHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();

        var compared = await CompareAsync(ClosedInMay(basis, $"{ResourceKind.Column}:{_second.Id}"), month);

        Assert.Equal(expected, string.Join(", ", compared.Changes.Select(c => c.ColumnCode)));
    }

    /// <summary>The only role is given for May and June: the comparison of May shows what the grid of May does.</summary>
    [Fact]
    public async Task A_comparison_is_shown_to_a_role_given_for_that_month()
    {
        var compared = await CompareAsync(NarrowedReader.Of(May, June), May);

        Assert.Equal("FIRST, SECOND", string.Join(", ", compared.Changes.Select(c => c.ColumnCode)));
    }

    /// <summary>The refusal stays in every case; it names the first closed month the role sees, or none.</summary>
    [Theory]
    [InlineData(false, new[] { May, June }, "202605")]
    [InlineData(true, new[] { May, June }, "202606")]
    [InlineData(true, new[] { May }, null)]
    public async Task A_refusal_to_delete_names_a_closed_month_the_role_sees(bool limited, int[] closed, string? named)
    {
        var basis = new AccessBuilder { UserId = Reader }
            .Permission(DeleteDocumentHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build();
        var profile = limited ? ClosedInMay(basis, $"{ResourceKind.Sheet}:{_sheet.Id}") : basis;
        var deletion = Substitute.For<IDocumentDeletionStore>();
        deletion.LockFreezeFactsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new DocumentFreezeFacts(ProjectStatus.Active, IsArchiving: false, [.. closed.Select(Closed)]));

        var refused = await Assert.ThrowsAsync<DomainException>(() => Delete(profile, deletion).HandleAsync(DocumentId, CancellationToken.None));

        Assert.Equal("ECR-DOC-0409", refused.ErrorCode);
        Assert.Equal("PeriodClosed", refused.Details!["reason"]);
        Assert.Equal(named, refused.Details.GetValueOrDefault("periodKey"));
        var told = refused.Message + JsonSerializer.Serialize(refused.Details);
        Assert.Equal(!limited, told.Contains(May.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        await deletion.DidNotReceiveWithAnyArgs().DeleteAsync(default, default);
    }

    /// <summary>The owner is asked before the entries of others are lost; the list has the months the role sees.</summary>
    [Theory]
    [InlineData(false, "202605, 202606")]
    [InlineData(true, "202606")]
    public async Task The_entries_of_others_are_listed_by_the_months_of_the_role(bool limited, string expected)
    {
        var basis = new AccessBuilder { UserId = Reader, OwnerScopedProjects = new HashSet<int> { AccessBuilder.ProjectId } }
            .Permission(DeleteDocumentHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build();
        var profile = limited ? ClosedInMay(basis, $"{ResourceKind.Sheet}:{_sheet.Id}") : basis;
        var deletion = Substitute.For<IDocumentDeletionStore>();
        deletion.LockHumanFreezeFactsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new DocumentFreezeFacts(ProjectStatus.Active, IsArchiving: false, []));
        deletion.LockWorkflowFactsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(new DocumentWorkflowFacts([], HasWorkflowHistory: false));
        deletion.FindLostDataAsync(DocumentId, Reader, Arg.Any<CancellationToken>()).Returns(new DocumentLostData(
            3, [new DocumentLostDataRow(12, "Another person", "S", "T", May, 2), new DocumentLostDataRow(12, "Another person", "S", "T", June, 1)],
            Truncated: false));

        var refused = await Assert.ThrowsAsync<DomainException>(() => Delete(profile, deletion).HandleAsync(DocumentId, CancellationToken.None));

        Assert.Equal("HasAssigneeData", refused.Details!["reason"]);
        var months = JsonSerializer.SerializeToElement(refused.Details["lostData"]).EnumerateArray().Select(r => r.GetProperty("periodKey").GetInt32());
        Assert.Equal(expected, string.Join(", ", months));
        Assert.Equal("3", refused.Details["totalEdits"]);
        Assert.Equal(limited ? 2L : 0L, refused.Details["hiddenEdits"]);
        await deletion.DidNotReceiveWithAnyArgs().DeleteAsync(default, default);
    }

    /// <summary>The list is cut, the number of the edits it does not show is not: it is that of all rows.</summary>
    [Fact]
    public void The_edits_that_are_not_listed_are_counted_over_all_rows()
    {
        DocumentLostDataRow Row(int month, long edits) => new(12, "Another person", "S", "T", month, edits);
        var all = new DocumentLostData(
            1_000, [.. Enumerable.Repeat(Row(June, 10), 60), .. Enumerable.Repeat(Row(May, 4), 100)], Truncated: false);

        var (seen, hidden) = all.For(r => r.PeriodKey == June);

        Assert.Equal(DocumentLostData.MaxRows, seen.Rows.Count);
        Assert.True(seen.Truncated);
        Assert.Equal(1_000, seen.TotalEdits);
        Assert.Equal(400, hidden);
    }

    /// <summary>The months of an answer about a year.</summary>
    [Theory]
    [InlineData(false, "202605, 202606")]
    [InlineData(true, "202606")]
    public async Task The_months_of_a_year_are_those_the_role_sees(bool limited, string expected)
    {
        var basis = new AccessBuilder { UserId = Reader }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();
        var profile = limited ? ClosedInMay(basis, $"{ResourceKind.Sheet}:{_sheet.Id}") : basis;

        var months = await DocumentVisibility.VisiblePeriodsAsync(
            Of(profile).Access, profile, documents: null, DocumentId, [May, June], CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", months));
    }

    /// <summary>
    /// The role is given for May and one sheet. A document that was made without that sheet shows nothing in May, so neither a list of months
    /// nor a refusal names it; a document with the sheet does.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_month_opened_for_a_sheet_the_document_does_not_have_is_not_named(bool has)
    {
        var template = new TemplateBuilder();
        var (own, other) = (template.Sheet("OWN"), template.Sheet("OTHER"));
        template.Table(own, "T1");
        template.Table(other, "T2");
        var profile = NarrowedReader.Of(May, May, sheets: new HashSet<string> { "OTHER" });
        var documents = Substitute.For<IDocumentStore>();
        IReadOnlyList<int> sheets = has ? [own.Id, other.Id] : [own.Id];
        documents.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(sheets);
        var access = Substitute.For<IAccessDecisionService>();
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build()));

        var listed = await DocumentVisibility.VisiblePeriodsAsync(access, profile, documents, DocumentId, [May, June], CancellationToken.None);
        var refused = await NamedMonths.TextAsync(
            DocumentId, [May], NamedMonths.For(access, profile, documents), CancellationToken.None);

        Assert.Equal(has ? [May] : Array.Empty<int>(), listed);
        Assert.Equal(has ? "2026-05" : null, refused);
    }

    /// <summary>The refusal stays; it names the month of the copy only to a role that sees it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refusal_to_delete_a_copy_names_a_month_the_role_sees(bool limited)
    {
        var basis = new AccessBuilder { UserId = Reader }
            .Permission(DocumentSheetCopyHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build();
        var (documents, access, user) = Of(limited ? ClosedInMay(basis, $"{ResourceKind.Sheet}:{_sheet.Id}") : basis);
        var copies = Substitute.For<IDocumentSheetCopyStore>();
        copies.FindAsync(DocumentId, 77, Arg.Any<CancellationToken>()).Returns(new SheetCopyRef(77, 70, _sheet.Id, 2, IsCopy: true));
        copies.FindBlockingStateAsync(DocumentId, 77, Arg.Any<CancellationToken>())
            .Returns(new SheetCopyWorkflowBlock(May, DocumentStatus.Approved));
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        var gate = Substitute.For<ISheetEditGate>();
        gate.EnterStructureAsync(DocumentId, true, Arg.Any<CancellationToken>()).Returns(1);
        var handler = new DocumentSheetCopyHandler(
            documents, copies, Substitute.For<IMetadataCache>(), gate, access, uow, Substitute.For<IAuditWriter>(), user,
            new TestClock(DateTime.UnixEpoch));

        var refused = await Assert.ThrowsAsync<DomainException>(() => handler.DeleteCopyAsync(DocumentId, 77, CancellationToken.None));

        var told = refused.Message + JsonSerializer.Serialize(refused.Details);
        Assert.Equal(!limited, told.Contains(May.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        await copies.DidNotReceiveWithAnyArgs().DeleteCopyAsync(default, default, default);
    }

    /// <summary>The months opened for documents of a project.</summary>
    [Theory]
    [InlineData(false, "202605, 202606")]
    [InlineData(true, "202606")]
    public async Task Opened_months_are_listed_by_the_months_of_the_role(bool limited, string expected)
    {
        var basis = new AccessBuilder { UserId = Reader }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();
        var (_, access, user) = Of(limited ? ClosedInMay(basis, $"{ResourceKind.Sheet}:{_sheet.Id}") : basis);
        var store = Substitute.For<IDocumentPeriodReopenStore>();
        store.ListActiveForProjectAsync(AccessBuilder.ProjectId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new List<ProjectDocumentReopenItem>
            {
                new(1, DocumentId, "DOC", May, DateTime.UnixEpoch.AddDays(1), "Reason", "Admin"),
                new(2, DocumentId, "DOC", June, DateTime.UnixEpoch.AddDays(1), "Reason", "Admin"),
            });

        var listed = await new ListProjectDocumentReopensHandler(store, access, user, new TestClock(DateTime.UnixEpoch))
            .HandleAsync(AccessBuilder.ProjectId, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", listed.Items.Select(i => i.PeriodKey)));
    }

    /// <summary>The basis with a second role that closes one resource in May and gives nothing.</summary>
    private static AccessProfile ClosedInMay(AccessProfile basis, string resource) => NarrowedReader.ClosedIn(basis, May, resource);

    private static Period Closed(int month)
    {
        var first = new DateOnly(month / 100, month % 100, 1);
        var period = new Period(AccessBuilder.ProjectId, new PeriodKey(month), (byte)(month % 100), first, first.AddMonths(1).AddDays(-1));
        period.AdvanceTo(PeriodState.Closed, DateTime.UnixEpoch);
        return period;
    }

    /// <summary>A submitted version of the month against the document as it is: both columns of its only row have changed.</summary>
    private Task<DocumentCompareDto> CompareAsync(AccessProfile profile, int month)
    {
        var (documents, access, user) = Of(profile);
        documents.GetTemplateVersionIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(_snapshot.TemplateVersionId);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_snapshot);
        SubmissionPayloadCell[] Cells(string value) => [new(1, _first.Id, value, null), new(1, _second.Id, value, null)];
        var versions = Substitute.For<IDocumentVersionStore>();
        versions.FindAsync(DocumentId, VersionId, Arg.Any<CancellationToken>())
            .Returns(new DocumentVersionPayload(VersionId, month, JsonSerializer.Serialize(Cells("1")), _sheet.Id));
        versions.ReadCurrentAsync(DocumentId, new PeriodKey(month), Arg.Any<CancellationToken>()).Returns(Cells("2"));
        versions.DescribeRowsAsync(default, default, default!, default)
            .ReturnsForAnyArgs(new Dictionary<long, RowLabel> { [1] = new("T", "R1") });
        versions.ColumnCodesAsync(default!, default)
            .ReturnsForAnyArgs(new Dictionary<int, string> { [_first.Id] = "FIRST", [_second.Id] = "SECOND" });

        return new CompareDocumentVersionsHandler(
                new GetDocumentHandler(documents, access, user), versions, documents, metadata, Substitute.For<IDocumentHeaderStore>(), access, user)
            .HandleAsync(DocumentId, VersionId, CompareDocumentVersionsHandler.Current, CancellationToken.None);
    }

    private DeleteDocumentHandler Delete(AccessProfile profile, IDocumentDeletionStore deletion)
    {
        var (documents, access, user) = Of(profile);
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        var gate = Substitute.For<ISheetEditGate>();
        gate.EnterStructureAsync(DocumentId, true, Arg.Any<CancellationToken>()).Returns(1);

        return new DeleteDocumentHandler(
            documents, deletion, Substitute.For<IWorkflowStore>(), gate, access, uow, Substitute.For<IAuditWriter>(), user,
            new TestClock(DateTime.UnixEpoch));
    }

    /// <summary>The document, owned by the reader, and the limits of his role in it.</summary>
    private (IDocumentStore Documents, IAccessDecisionService Access, ICurrentUser User) Of(AccessProfile profile)
    {
        var documents = Substitute.For<IDocumentStore>();
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>()).Returns(new DocumentSummary(
            DocumentId, AccessBuilder.ProjectId, "DOC", DateTime.UnixEpoch, 1, new Dictionary<string, string>(), IncludedSheetCodes: ["S"])
        {
            OwnerUserId = Reader,
        });
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Reader, Arg.Any<CancellationToken>()).Returns(profile);
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, _snapshot, Reader, DocumentId));
        access.ReadScopesAsync(profile, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, DocumentReadScope>
            {
                [DocumentId] = DocumentReadScope.For(profile, AccessBuilder.ProjectId, _snapshot, Reader, DocumentId),
            });
        access.CanReadDocumentAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentAsync(profile, DocumentId, Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Reader);
        return (documents, access, user);
    }
}
