using Ecr.Adapters.Excel;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// CNT-1 (аудит 2026-12): карта книги читається БЕЗ обчислення формул — це перше, що перегляд читає з чужого файлу,
/// ще до будь-якої перевірки карти.
/// </summary>
/// <remarks>
/// Доказ обчислення: формула-рядок <c>"{""documentId"":2}"</c> без збереженого результату доти ОБЧИСЛЮВАЛАСЯ в JSON карти,
/// і відмова була «книга з іншого документа» (2 ≠ 1). Експорт пише карту лише текстом, тож формула в карті — зіпсована карта.
/// </remarks>
public sealed class ExcelImporterMapFormulaTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-1")]
    [InlineData(null)]
    [InlineData("{\"documentId\":1}")]
    public async Task Формула_в_карті_не_обчислюється_і_дає_зіпсовану_карту(string? saved)
    {
        var bytes = RawFormulaWorkbook.Create(
            wb => wb.AddWorksheet(ExcelWorkbookMap.SheetName).Cell(1, 1).Value = "p",
            new Dictionary<string, (string, string?)> { ["A1"] = ("\"{\"\"documentId\"\":2}\"", saved) });

        using var file = new MemoryStream(bytes);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Importer().PreviewAsync(1, file, CancellationToken.None));

        Assert.Equal("ECR-IMP-0422", error.ErrorCode);
        Assert.Equal("err.ECR-IMP-0422.mapBroken", error.Details!["messageKey"]);
    }

    private static ExcelImporter Importer()
        => new(
            Substitute.For<IMetadataCache>(),
            Substitute.For<IRegistryStore>(),
            Substitute.For<IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            Substitute.For<IImportPreviewStore>(),
            patch: null!,
            new ImportDiffBuilder(),
            Substitute.For<ICellStore>(),
            Substitute.For<IRowStore>(),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<IBackgroundJobScheduler>(),
            Substitute.For<ISheetEditGate>());
}
