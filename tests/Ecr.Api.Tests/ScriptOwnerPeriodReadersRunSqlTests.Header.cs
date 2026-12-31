using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F400, portion 7: the header belongs to the document, so every month reads the same one, wherever the columns of the months are kept.</summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>February holds 5, the header 3; March reads both.</summary>
    /// <param name="layout">A page per month with <c>Collection:MonthColumnRouting</c>, or the year layout.</param>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns)]
    [InlineData(TemplateLayout.PerMonthCopies)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F400-7")]
    public async Task A_month_of_a_routed_document_reads_the_header(TemplateLayout layout)
    {
        var (world, _, _) = await RoutedAsync(layout, common: false, read: "row.IN[2] * header.FACTOR");
        await using (var db = world.Builder.CreateContext())
        {
            var factor = new HeaderFieldDef(world.Doc.TemplateVersionId, EcrCode.Create("FACTOR"), Name("Factor"), 1, CellDataType.Decimal);
            db.HeaderFieldDefs.Add(factor);
            await db.SaveChangesAsync();
            db.DocumentHeaderValues.Add(new DocumentHeaderValue(world.Doc.DocumentId, factor.Id, new DocumentHeaderValueData { ValueNumeric = 3m }));
            await db.SaveChangesAsync();
        }

        await using var harness = await RoutedHarnessAsync(layout, minutes: 0);
        await harness.RunAsync(world, Period(3));

        Assert.Equal("Z|15", await ReaderValueAsync(world, 3));
    }
}
