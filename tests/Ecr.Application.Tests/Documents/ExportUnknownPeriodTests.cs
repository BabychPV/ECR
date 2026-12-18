using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// S-2 (аудит 17.12, хвіст CNT-4): експорт за ключем періоду, якого в проєкті документа НЕМАЄ (209912), — та сама відмова
/// «періоду немає», що в імпорті (<c>404 ECR-DOC-0404 periodEmpty</c>), і ДО постановки задачі; вивантаження CSV/JSON
/// (повтор задачі) так само не заводить екземплярів таблиць.
/// </summary>
/// <remarks>
/// Мутація (червоніє): прибрати <c>DocumentPeriodGuard.RequireAsync</c> в <see cref="ExportDocumentHandler"/> — задача
/// стає в чергу (202); у <see cref="DocumentDataExporter"/> — <c>EnsureTableInstancesAsync</c> отримує вигаданий період.
/// </remarks>
public sealed class ExportUnknownPeriodTests
{
    private const long DocumentId = 800;
    private const int UnknownPeriod = 209912;
    private const int KnownPeriod = 202601;

    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();

    public ExportUnknownPeriodTests()
    {
        _periods.FindPeriodBoundsAsync(DocumentId, UnknownPeriod, Arg.Any<CancellationToken>()).Returns((PeriodBounds?)null);
        _periods.FindPeriodBoundsAsync(DocumentId, KnownPeriod, Arg.Any<CancellationToken>())
                .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("xlsx")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "S-2")]
    public async Task Період_якого_немає_в_проєкті_не_ставить_задачі_і_дає_404(string format)
    {
        var (handler, jobs) = Handler();

        var error = await Assert.ThrowsAsync<NotFoundException>(
            () => handler.HandleAsync(DocumentId, Options(UnknownPeriod), CancellationToken.None, format));

        Assert.Equal("ECR-DOC-0404", error.ErrorCode);
        Assert.Equal("err.ECR-DOC-0404.periodEmpty", error.Details!["messageKey"]);
        await jobs.DidNotReceiveWithAnyArgs().EnqueueAsync<IExcelExportJob>(null, CancellationToken.None);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "S-2")]
    public async Task Наявний_період_ставить_задачу_як_і_доти()
    {
        var (handler, jobs) = Handler();

        await handler.HandleAsync(DocumentId, Options(KnownPeriod), CancellationToken.None, "csv");

        await jobs.ReceivedWithAnyArgs(1).EnqueueAsync<IExcelExportJob>(null, CancellationToken.None);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "S-2")]
    public async Task Вивантаження_за_відсутнім_періодом_не_створює_екземплярів()
    {
        var rows = Substitute.For<IRowStore>();
        var exporter = new DocumentDataExporter(
            Substitute.For<ICellStore>(), rows, Substitute.For<IMetadataCache>(), Substitute.For<IRegistryStore>(),
            periods: _periods);

        var error = await Assert.ThrowsAsync<NotFoundException>(() => exporter.ExportAsync(
            DocumentId, UnknownPeriod, DocumentExportFormat.Csv, includeFormulas: false, CancellationToken.None));

        Assert.Equal("err.ECR-DOC-0404.periodEmpty", error.Details!["messageKey"]);
        await rows.DidNotReceiveWithAnyArgs().EnsureTableInstancesAsync(default, default, default);
    }

    private static ExcelExportOptions Options(int periodKey) => new(false, false, "en", periodKey);

    private (ExportDocumentHandler Handler, IBackgroundJobScheduler Jobs) Handler()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
              .Returns(new AccessBuilder { UserId = 9 }.Permission(ExportDocumentHandler.Permission).Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
              .Returns(ReadScopes.Everything(new TemplateVersionSnapshot(
                  1, 0, [], new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>())));
        return (
            new ExportDocumentHandler(
                jobs, access, user, Substitute.For<IAuditWriter>(), Substitute.For<Ecr.Domain.Abstractions.IClock>(),
                periods: _periods),
            jobs);
    }
}
