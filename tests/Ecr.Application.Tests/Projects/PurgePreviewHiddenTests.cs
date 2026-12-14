using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ b27 (P-1201-LIMITS, картка submitted-lock-rest AC-2): попередній перегляд видалення проєкту й документа — за тим самим
/// правилом видимості, що й відмова: невидимих викликачеві залежних і документів з мапами подій не названо й не пораховано.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ (кожна → червоний відповідний тест): у <c>PreviewAsync</c> обох обробників віддати <c>facts.Dependants</c> замість
/// видимих → «…залежні…» червоні; прибрати підміну причини на «приховані» → «…причина_прихованих…» червоні;
/// віддати <c>facts.EventMaps</c> замість видимих → «…мапи_подій…» червоні; у <c>Refuse</c> порахувати
/// <c>facts.EventMaps</c> замість видимих → «Відмова_мапи_подій…» червоний.
/// </remarks>
public sealed class PurgePreviewHiddenTests
{
    private const int UserId = 9;
    private const int ProjectId = 10;
    private const long DocumentId = 101;

    private readonly IProjectPurgeStore _projects = Substitute.For<IProjectPurgeStore>();
    private readonly IDocumentPurgeStore _documents = Substitute.For<IDocumentPurgeStore>();
    private readonly ISheetEditGate _gate = Substitute.For<ISheetEditGate>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();

    public PurgePreviewHiddenTests()
    {
        _user.UserId.Returns(UserId);
        _gate.EnterStructureAsync(Arg.Any<long>(), true, Arg.Any<CancellationToken>()).Returns(1);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }
                .Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage)
                .Permission(PurgeProjectHandler.Permission)
                .Build());

        // 502 і 602 — невидимі викликачеві документи.
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<long>(1) is 502 or 602 ? EditDecision.Deny(EditDenyReason.NoGrant) : EditDecision.Allow());
    }

    private static readonly ProjectPurgeDependant Visible = new(501, "LAND-2026", "LANDUI2026", "x");
    private static readonly ProjectPurgeDependant Hidden = new(502, "SECRET-2026", "OTHER", "x");

    private void ProjectFacts(
        IReadOnlyList<ProjectPurgeDependant>? dependants = null, IReadOnlyList<ProjectPurgeDependant>? eventMaps = null)
        => _projects.ReadFactsAsync(ProjectId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new ProjectPurgeFacts(
                "P", ProjectStatus.Active, false, 2,
                [new ProjectPurgeDocument(101, "A", "T", 1), new ProjectPurgeDocument(602, "B", "T", 1)],
                new ProjectPurgeCounts(1, 0, 0, 0, 0, 0, 0, 0), [], [], dependants ?? [], eventMaps ?? [], [], []));

    private void DocumentFacts(
        IReadOnlyList<ProjectPurgeDependant>? dependants = null, IReadOnlyList<ProjectPurgeDependant>? eventMaps = null)
        => _documents.ReadFactsAsync(DocumentId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentPurgeFacts(
                ProjectId, "P", ProjectStatus.Active, false, "DOC-A", "T", new DocumentPurgeCounts(1, 0, 0, 0, 0, 0, 0, 0),
                [], [], dependants ?? [], eventMaps ?? [], []));

    private PurgeProjectHandler Project() => new(_projects, _gate, _access, _user, _uow, Substitute.For<IAuditWriter>(), Substitute.For<IClock>(), Substitute.For<IProjectStore>());

    private PurgeDocumentHandler Document() => new(_documents, _gate, _access, _user, _uow, Substitute.For<IAuditWriter>(), Substitute.For<IClock>());

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Перегляд_проєкту_невидимі_залежні_не_названо_не_пораховано_причина_прихованих()
    {
        ProjectFacts(dependants: [Visible, Hidden]);

        var preview = await Project().PreviewAsync(ProjectId, CancellationToken.None);

        Assert.Equal([501L], preview.Dependants.Select(d => d.DocumentId));
        Assert.DoesNotContain(preview.Dependants, d => d.BusinessKey == "SECRET-2026" || d.ProjectCode == "OTHER");
        Assert.Equal(PurgeProjectHandler.DependantsHiddenKey, preview.Blocker);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Перегляд_проєкту_усі_залежні_видимі_звичайна_причина()
    {
        ProjectFacts(dependants: [Visible]);

        var preview = await Project().PreviewAsync(ProjectId, CancellationToken.None);

        Assert.Single(preview.Dependants);
        Assert.Equal(PurgeProjectHandler.DependantsKey, preview.Blocker);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Перегляд_проєкту_мапи_подій_невидимого_документа_не_названо()
    {
        ProjectFacts(eventMaps: [new ProjectPurgeDependant(101, "A", "P", "m"), new ProjectPurgeDependant(602, "B", "P", "m")]);

        var preview = await Project().PreviewAsync(ProjectId, CancellationToken.None);

        Assert.Equal(["A"], preview.EventMaps.Select(d => d.BusinessKey));
        Assert.Equal(PurgeProjectHandler.EventMapKey, preview.Blocker);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Відмова_проєкту_мапи_подій_лише_видимі_документи_й_їх_кількість()
    {
        ProjectFacts(eventMaps: [new ProjectPurgeDependant(101, "A", "P", "m"), new ProjectPurgeDependant(602, "B", "P", "m")]);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Project().HandleAsync(ProjectId, new PurgeProjectRequest("P", "причина"), CancellationToken.None));

        Assert.Equal("A", error.Details!["documents"]);
        Assert.Equal("1", error.Details["count"]);
        Assert.DoesNotContain("B", error.Details["documents"]!.ToString()!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Перегляд_документа_невидимі_залежні_не_названо_не_пораховано_причина_прихованих()
    {
        DocumentFacts(dependants: [Visible, Hidden]);

        var preview = await Document().PreviewAsync(DocumentId, CancellationToken.None);

        Assert.Equal([501L], preview.Dependants.Select(d => d.DocumentId));
        Assert.Equal(PurgeDocumentHandler.DependantsHiddenKey, preview.Blocker);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Перегляд_документа_усі_залежні_видимі_звичайна_причина_і_мапи_подій_видимі()
    {
        DocumentFacts(dependants: [Visible], eventMaps: [new ProjectPurgeDependant(101, "A", "P", "m"), new ProjectPurgeDependant(602, "B", "P", "m")]);

        var preview = await Document().PreviewAsync(DocumentId, CancellationToken.None);

        Assert.Single(preview.Dependants);
        Assert.Equal(["A"], preview.EventMaps.Select(d => d.BusinessKey));
        Assert.Equal(PurgeDocumentHandler.EventMapKey, preview.Blocker);
    }
}
