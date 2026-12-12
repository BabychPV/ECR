using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// CNT-4 (аудит 2026-12): період книги (<c>map.PeriodKey</c>) — дані з файлу. Доти перегляд імпорту одразу кликав
/// <c>EnsureTableInstancesAsync</c> з ним, а той (через <c>doc.fn_VersionOf</c>, що для будь-якого ключа дає версію)
/// заводив <c>doc.TableInstance</c> і ставив перерахунок для будь-якого періоду — 209912 теж.
/// </summary>
/// <remarks>
/// Мутація (червоніє): прибрати перевірку <c>DocumentPeriodGuard.ExistsAsync</c> у <c>ExcelImporter.PreviewAsync</c> —
/// <c>EnsureTableInstancesAsync</c> отримує виклик для періоду, якого в проєкті документа немає.
/// </remarks>
public sealed class ExcelImporterUnknownPeriodTests
{
    private const long DocumentId = 42;
    private const int UnknownPeriod = 209912;

    private static readonly JsonSerializerOptions MapOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-4")]
    public async Task Період_якого_немає_в_проєкті_нічого_не_створює_і_дає_404()
    {
        var rows = Substitute.For<IRowStore>();
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(DocumentId, UnknownPeriod, Arg.Any<CancellationToken>())
               .Returns((PeriodBounds?)null);

        using var file = Workbook(UnknownPeriod);

        var error = await Assert.ThrowsAsync<NotFoundException>(
            () => Importer(rows, periods).PreviewAsync(DocumentId, file, CancellationToken.None));

        Assert.Equal("err.ECR-DOC-0404.periodEmpty", error.Details!["messageKey"]);
        await rows.DidNotReceiveWithAnyArgs().EnsureTableInstancesAsync(default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-4")]
    public async Task Наявний_період_як_і_доти_доходить_до_створення_екземплярів()
    {
        const int known = 202601;
        var rows = Substitute.For<IRowStore>();
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(DocumentId, known, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        using var file = Workbook(known);

        // Екземплярів у двійника немає — далі та сама відмова «період порожній», але ПІСЛЯ створення.
        await Assert.ThrowsAsync<NotFoundException>(
            () => Importer(rows, periods).PreviewAsync(DocumentId, file, CancellationToken.None));

        await rows.Received(1).EnsureTableInstancesAsync(DocumentId, new PeriodKey(known), Arg.Any<CancellationToken>());
    }

    private static MemoryStream Workbook(int periodKey)
    {
        var map = new ExcelWorkbookMap(DocumentId, periodKey, TemplateVersionId: 1, Tables: []);
        using var workbook = new XLWorkbook();
        workbook.Worksheets.Add("Data").Cell(1, 1).Value = "x";
        workbook.Worksheets.Add(ExcelWorkbookMap.SheetName).Cell(1, 1).Value = JsonSerializer.Serialize(map, MapOptions);

        var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }

    private static ExcelImporter Importer(IRowStore rows, IPeriodStore periods)
        => new(
            Substitute.For<IMetadataCache>(),
            Substitute.For<IRegistryStore>(),
            Substitute.For<IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            Substitute.For<IImportPreviewStore>(),
            patch: null!,
            new ImportDiffBuilder(),
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IUnitOfWork>(),
            Substitute.For<IBackgroundJobScheduler>(),
            Substitute.For<ISheetEditGate>(),
            periods: periods);
}
