using Ecr.Adapters.Excel;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// S-2 (аудит 17.12, хвіст CNT-4): книга xlsx за періодом, якого в проєкті документа немає (задачу можна повторити з
/// будь-яким ключем), — відмова «періоду немає» ДО <c>EnsureTableInstancesAsync</c>.
/// </summary>
/// <remarks>Мутація (червоніє): прибрати <c>DocumentPeriodGuard.RequireAsync</c> в <c>ExcelExporter.ExportAsync</c>.</remarks>
public sealed class ExcelExporterUnknownPeriodTests
{
    private const long DocumentId = 42;
    private const int UnknownPeriod = 209912;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "S-2")]
    public async Task Період_якого_немає_в_проєкті_не_створює_екземплярів()
    {
        var rows = Substitute.For<IRowStore>();
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(DocumentId, UnknownPeriod, Arg.Any<CancellationToken>()).Returns((PeriodBounds?)null);
        var exporter = new ExcelExporter(
            Substitute.For<ICellStore>(), rows, Substitute.For<IMetadataCache>(), Substitute.For<IStyleCatalog>(),
            Substitute.For<IRegistryStore>(), new StyleMapper(), new FormulaTranslator(), periods: periods);

        var error = await Assert.ThrowsAsync<NotFoundException>(() => exporter.ExportAsync(
            DocumentId,
            new ExcelExportOptions(IncludeFormulas: false, IncludeStyles: false, Language: "en", PeriodKey: UnknownPeriod),
            CancellationToken.None));

        Assert.Equal("err.ECR-DOC-0404.periodEmpty", error.Details!["messageKey"]);
        await rows.DidNotReceiveWithAnyArgs().EnsureTableInstancesAsync(default, default, default);
    }
}
