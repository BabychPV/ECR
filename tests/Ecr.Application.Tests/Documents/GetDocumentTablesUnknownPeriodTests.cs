using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// CNT-4 (аудит 2026-12): перелік таблиць документа за період, якого в проєкті документа НЕМАЄ (209912), не заводить
/// екземплярів таблиць і не ставить перерахунку — порожній перелік, як для періоду без таблиць.
/// </summary>
/// <remarks>
/// Мутація (червоніє): прибрати перевірку <c>DocumentPeriodGuard.ExistsAsync</c> у <see cref="GetDocumentTablesHandler"/> —
/// <c>EnsureTableInstancesAsync</c> отримує виклик для вигаданого періоду.
/// </remarks>
public sealed class GetDocumentTablesUnknownPeriodTests
{
    private const long Document = 800;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-4")]
    public async Task Період_якого_немає_в_проєкті_не_створює_екземплярів()
    {
        var rows = Substitute.For<IRowStore>();
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(Document, 209912, Arg.Any<CancellationToken>()).Returns((PeriodBounds?)null);

        var result = await Handler(rows, periods).HandleAsync(Document, 209912, CancellationToken.None);

        Assert.Empty(result);
        await rows.DidNotReceiveWithAnyArgs().EnsureTableInstancesAsync(default, default, default);
        await rows.DidNotReceiveWithAnyArgs().GetTableInstancesAsync(default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-4")]
    public async Task Наявний_період_відкривається_як_і_доти()
    {
        var rows = Substitute.For<IRowStore>();
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(Document, 202601, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        await Handler(rows, periods).HandleAsync(Document, 202601, CancellationToken.None);

        await rows.Received(1).EnsureTableInstancesAsync(Document, new PeriodKey(202601), Arg.Any<CancellationToken>());
    }

    private static GetDocumentTablesHandler Handler(IRowStore rows, IPeriodStore periods)
    {
        var builder = new AccessBuilder { UserId = 9 }
            .Permission(GetDocumentTablesHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        return new GetDocumentTablesHandler(
            rows, Substitute.For<IPermitBindingStore>(), Substitute.For<IMetadataCache>(), access, user, periods: periods);
    }
}
