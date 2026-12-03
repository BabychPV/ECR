// tests/Ecr.Application.Tests/Documents/GetDocumentTablesSheetCopiesPeriodVersionTests.cs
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
/// ✎ B2 L4 (знахідка 8): групи копій аркушів у періоді ДО переносу «з місяця» — назва групи й номери копій знаходяться за
/// КОДОМ аркуша, бо склад документа вказує на аркуш чинної версії (інший Id), а перелік таблиць періоду показує аркуші
/// його власної версії.
/// </summary>
/// <remarks>
/// Мутаційний доказ: у <see cref="GetDocumentTablesHandler"/> прибрати пошук групи за кодом (лише <c>groupOf</c> за Id) —
/// червоніє <see cref="Період_до_переносу_показує_назву_і_номери_копій_за_кодом_аркуша"/>: назва лишається з шаблону, оригінал
/// без «1».
/// </remarks>
public sealed class GetDocumentTablesSheetCopiesPeriodVersionTests
{
    private const long Document = 800;
    private const int Version = 11;            // версія періоду (стара)
    private const int ComposedSheetId = 9999;  // аркуш складу документа — чинної версії (інший Id, той самий код)
    private const long CopyId = 5001;
    private const int Period = 209902;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Період_до_переносу_показує_назву_і_номери_копій_за_кодом_аркуша()
    {
        var world = new World(composedSheetId: ComposedSheetId);

        var result = await world.Handler().HandleAsync(Document, Period, CancellationToken.None);

        Assert.Equal(2, result.Count);
        var original = result.Single(r => r.SheetCopyId is null);
        var copy = result.Single(r => r.SheetCopyId == CopyId);
        Assert.Equal(1, original.CopyOrdinal);
        Assert.Equal(2, copy.CopyOrdinal);

        // Назва групи (задана в документі) і номери — як у періодах чинної версії.
        Assert.Equal("Група документа 1", original.DisplayNameL10n!.Get("en"));
        Assert.Equal("Група документа 2", copy.DisplayNameL10n!.Get("en"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Період_чинної_версії_знаходить_групу_за_Id_як_і_раніше()
    {
        // Склад документа вказує на той самий аркуш, що й версія періоду: збіг за Id (код не потрібен).
        var world = new World(composedSheetId: null);

        var result = await world.Handler().HandleAsync(Document, Period, CancellationToken.None);

        Assert.Equal("Група документа 1", result.Single(r => r.SheetCopyId is null).DisplayNameL10n!.Get("en"));
        Assert.Equal("Група документа 2", result.Single(r => r.SheetCopyId == CopyId).DisplayNameL10n!.Get("en"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Група_іншого_аркуша_з_іншим_кодом_назву_не_підміняє()
    {
        var world = new World(composedSheetId: ComposedSheetId, groupCode: "ANOTHER_SHEET");

        var result = await world.Handler().HandleAsync(Document, Period, CancellationToken.None);

        // Копій у цього аркуша немає: «<Назва>» шаблону без номера, групу чужого коду не взято.
        Assert.All(result, r => Assert.NotEqual("Група документа 1", r.DisplayNameL10n!.Get("en")));
    }

    private sealed class World(int? composedSheetId, string groupCode = "SHEET_A")
    {
        public GetDocumentTablesHandler Handler()
        {
            var template = new TemplateBuilder { TemplateVersionId = Version };
            var sheet = template.Sheet("SHEET_A");
            var table = template.Table(sheet, "T01", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
            template.Column(table, "C1");
            var snapshot = template.Build();

            var builder = new AccessBuilder { UserId = 9 }
                .Permission(GetDocumentTablesHandler.Permission)
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);

            var access = Substitute.For<IAccessDecisionService>();
            access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
            access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
                  .Returns(EditDecision.Allow());
            access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
                  .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));

            var metadata = Substitute.For<IMetadataCache>();
            metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);

            var rows = Substitute.For<IRowStore>();
            rows.EnsureTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(0);
            rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns([
                    new TableInstanceRef(1, Document, table.Id, Version, Period),
                    new TableInstanceRef(2, Document, table.Id, Version, Period, SheetCopyId: CopyId),
                ]);

            // Склад документа: група оригінала з копією, назва задана в документі. SheetDefId групи — аркуш складу
            // (чинної версії, якщо composedSheetId заданий) і той самий код аркуша.
            var copies = Substitute.For<IDocumentSheetCopyStore>();
            copies.ListGroupsAsync(Document, Arg.Any<CancellationToken>())
                .Returns([
                    new SheetCopyGroupInfo(
                        composedSheetId ?? sheet.Id,
                        new LocalizedText(new Dictionary<string, string> { ["en"] = "Група документа" }),
                        [new SheetCopyOrdinal(CopyId, 2)],
                        groupCode),
                ]);
            copies.ChatMessageCountsAsync(Document, Arg.Any<CancellationToken>())
                .Returns(new Dictionary<long, int>());

            var user = Substitute.For<ICurrentUser>();
            user.UserId.Returns(9);

            return new GetDocumentTablesHandler(
                rows, Substitute.For<IPermitBindingStore>(), metadata, access, user, copies);
        }
    }
}
