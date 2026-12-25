using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Application.Tests.Recalculation;

/// <summary>
/// A recalculation reads the rows of the template in proportion to its formulas: the row of a formula is not searched from the first row for
/// each of them. Counted, not timed.
/// </summary>
public sealed class RecalculationRowSearchTests(ITestOutputHelper output)
{
    private const long DocumentId = 700;
    private const long MainInstance = 511;
    private const int Version = 1;
    private static readonly PeriodKey Period = new(202601);

    [Theory]
    [InlineData("[A] + 1")]
    // A range of a published formula is opened by the rows written down at the publication.
    [InlineData("SUM([T].[R1:R3].[A])")]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Four_times_the_formulas_read_four_times_the_rows(string expression)
    {
        var small = await ReadsOf(50, expression);
        var large = await ReadsOf(200, expression);
        output.WriteLine($"{expression}: {small} rows read for 50 formulas, {large} for 200");

        Assert.True(small > 0, "Nothing is counted.");
        Assert.True(large <= 4 * small, $"{large} rows read for 200 formulas, {small} for 50.");
    }

    private static async Task<long> ReadsOf(int rowCount, string expression)
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        var table = builder.Table(builder.Sheet("S"), "T");
        var (input, result) = (builder.Column(table, "A"), builder.Column(table, "F"));
        for (var r = 1; r <= rowCount; r++)
        {
            builder.Formula(table, expression, FormulaScope.Cell, result, builder.Row(table, $"R{r}", r));
        }

        var engine = new RealFormulaEngine();
        var edges = PublishChecks.Dependencies(builder.Version(), engine);
        var snapshot = builder.Build();
        var ids = Enumerable.Range(1, rowCount).ToDictionary(r => $"R{r}", r => 20000L + r);

        var cells = Substitute.For<ICellStore>();
        var rows = Substitute.For<IRowStore>();
        var metadata = Substitute.For<IMetadataCache>();
        var versions = Substitute.For<ITemplateVersionStore>();
        var units = Substitute.For<IUnitCatalog>();
        var uow = Substitute.For<IUnitOfWork>();
        var headers = Substitute.For<IDocumentHeaderStore>();
        var periods = Substitute.For<IPeriodStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ExpressionValue>());
        metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);
        rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new TableInstanceRef(MainInstance, DocumentId, table.Id, Version, Period.Value)]);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>> { [MainInstance] = ids });
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [MainInstance] =
                [
                    .. ids.Values.Select(id => new CellRecord(
                        new CellAddress(Period, id, input.Id), table.Id, new CellValueData { ValueNumeric = 1m })),
                ],
            });
        versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(edges);
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        periods.FindPeriodBoundsAsync(DocumentId, Period.Value, Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        var service = new RecalculationService(
            cells, rows, periods, metadata, versions, engine, units,
            Substitute.For<IRegistryStore>(), headers, Substitute.For<IAuditWriter>(),
            new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)), uow,
            Substitute.For<ISheetEditGate>());

        var read = CountedList<RowDef>.Into(table, "_rows");
        Assert.Equal(rowCount, await service.RecalculateAllAsync(DocumentId, Period, CancellationToken.None));
        return read.Reads;
    }
}
