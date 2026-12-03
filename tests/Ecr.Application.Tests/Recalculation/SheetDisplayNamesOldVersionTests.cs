// tests/Ecr.Application.Tests/Recalculation/SheetDisplayNamesOldVersionTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Recalculation;

/// <summary>
/// ✎ B2 (перенос «з місяця X»): прогін періоду &lt; X іде за знімком СТАРОЇ версії, а склад документа (групи аркушів,
/// назва групи, копії) вказує на аркуш ЧИННОЇ — Id різні, код той самий. <c>SHEETNAME()</c> старого періоду бере групу за
/// кодом аркуша, як перелік таблиць (<c>GetDocumentTablesHandler</c>, B2 L4 знахідка 8).
/// </summary>
/// <remarks>
/// Мутаційний доказ (локально, не комітиться): у <c>SheetDisplayNames.For</c> прибрати запасний пошук групи за кодом —
/// червоніє <see cref="Аркуш_старої_версії_бере_групу_складу_за_кодом"/>.
/// </remarks>
public sealed class SheetDisplayNamesOldVersionTests
{
    private const int OldVersionId = 7;
    private const int OldVesselSheet = 11;   // аркуш VESSEL старої версії (період до переносу)
    private const int OwnVesselSheet = 31;   // аркуш VESSEL чинної версії — у складі документа
    private const int OldVesselTable = 21;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Аркуш_старої_версії_бере_групу_складу_за_кодом()
    {
        var groups = new[]
        {
            new SheetCopyGroupInfo(
                OwnVesselSheet, new LocalizedText(new Dictionary<string, string> { ["en"] = "Contract" }),
                [new SheetCopyOrdinal(501, 2)], SheetCode: "VESSEL"),
        };

        Assert.Equal("Contract 1", SheetDisplayNames.For(OldSnapshot(), groups, copyId: null)[OldVesselSheet]);
        Assert.Equal("Contract 2", SheetDisplayNames.For(OldSnapshot(), groups, copyId: 501)[OldVesselSheet]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Група_іншого_коду_не_підставляється()
    {
        var groups = new[]
        {
            new SheetCopyGroupInfo(
                OwnVesselSheet, new LocalizedText(new Dictionary<string, string> { ["en"] = "Contract" }),
                [new SheetCopyOrdinal(501, 2)], SheetCode: "OTHER"),
        };

        Assert.Equal("Vessel", SheetDisplayNames.For(OldSnapshot(), groups, copyId: null)[OldVesselSheet]);
    }

    private static TemplateVersionSnapshot OldSnapshot()
    {
        var vessel = new SheetDef(OldVersionId, EcrCode.Create("VESSEL"), Name("en", "Vessel"), 1);
        SetId(vessel, OldVesselSheet);
        var table = new TableDef(OldVesselSheet, EcrCode.Create("VT"), Name("en", "T"), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, OldVesselTable);
        vessel.AddTable(table);

        return new TemplateVersionSnapshot(
            OldVersionId, 0, [vessel], new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());
    }

    private static LocalizedText Name(string language, string value)
        => new(new Dictionary<string, string> { [language] = value });

    private static void SetId(object entity, int id)
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
}
