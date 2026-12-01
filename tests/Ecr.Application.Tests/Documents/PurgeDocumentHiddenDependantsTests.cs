using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>AC-1 (P-1201-LIMITS): видалення документа з даними — невидимі залежні не названо й не пораховано.</summary>
/// <remarks>Мутація: у <c>PurgeDocumentHandler.VisibleAsync</c> не фільтрувати за <c>CanReadDocumentAsync</c> — червоний.</remarks>
public sealed class PurgeDocumentHiddenDependantsTests
{
    private const long DocumentId = 101;

    private readonly IDocumentPurgeStore _purge = Substitute.For<IDocumentPurgeStore>();
    private readonly ISheetEditGate _gate = Substitute.For<ISheetEditGate>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();

    public PurgeDocumentHiddenDependantsTests()
    {
        _user.UserId.Returns(9);
        _gate.EnterStructureAsync(DocumentId, true, Arg.Any<CancellationToken>()).Returns(1);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage)
                .Permission(PurgeDocumentHandler.Permission)
                .Build());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<long>(1) == 502 ? EditDecision.Deny(EditDenyReason.NoGrant) : EditDecision.Allow());
        _purge.ReadFactsAsync(DocumentId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Facts());
    }

    private static DocumentPurgeFacts Facts(params ProjectPurgeDependant[] dependants)
        => new(
            AccessBuilder.ProjectId, "P", ProjectStatus.Active, false, "DOC-A", "T", new DocumentPurgeCounts(1, 0, 0, 0, 0, 0, 0, 0),
            [], [], dependants, [], []);

    private PurgeDocumentHandler Handler()
        => new(_purge, _gate, _access, _user, _uow, Substitute.For<IAuditWriter>(), Substitute.For<IClock>());

    [Theory]
    [InlineData(502, "err.ECR-DOC-0409.purgeHasDependantsHidden", null, "P1/LAND")]
    [InlineData(503, "err.ECR-DOC-0409.purgeHasDependants", "2", "P1/LAND, P2/OTHER")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Кількість_залежних_лише_коли_видно_всіх(long second, string key, string? count, string names)
    {
        _purge.ReadFactsAsync(DocumentId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Facts(
            new ProjectPurgeDependant(501, "LAND", "P1", "x"), new ProjectPurgeDependant(second, "OTHER", "P2", "x")));

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(DocumentId, new PurgeDocumentRequest("DOC-A", "причина"), CancellationToken.None));

        Assert.Equal(key, error.Details!["messageKey"]);
        Assert.Equal(count, error.Details.GetValueOrDefault("count"));
        Assert.Equal(names, error.Details["dependants"]);
    }
}