using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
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

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// The answers about a document follow the months of the role, as the grid does: the comparison of two versions and the refusal to delete
/// a document.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait("Requirement", "pc2-role-months")]
public sealed class AnswersFollowRoleMonthsTests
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
        await deletion.DidNotReceiveWithAnyArgs().DeleteAsync(default, default);
    }

    /// <summary>The basis with a second role that closes one resource in May and gives nothing.</summary>
    private static AccessProfile ClosedInMay(AccessProfile basis, string resource)
        => new()
        {
            OwnerScopedProjectIds = basis.OwnerScopedProjectIds,
            CacheKey = basis.CacheKey,
            UserId = basis.UserId,
            SecurityStamp = basis.SecurityStamp,
            Permissions = basis.Permissions,
            Grants = basis.Grants,
            Denies = basis.Denies,
            RoleIds = basis.RoleIds,
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [AccessBuilder.ProjectId] = new(
                    new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed =
                    [
                        new NarrowedAccess(
                            null, new PeriodKey(May), new PeriodKey(May), new Dictionary<string, GrantLevel>(),
                            new HashSet<string> { resource }, new HashSet<int> { 5 }, new HashSet<string>()),
                    ],
                },
            },
        };

    private static Period Closed(int month)
    {
        var first = new DateOnly(month / 100, month % 100, 1);
        var period = new Period(AccessBuilder.ProjectId, new PeriodKey(month), month % 100, first, first.AddMonths(1).AddDays(-1));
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
            .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, _snapshot, Reader));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Reader);
        return (documents, access, user);
    }
}
