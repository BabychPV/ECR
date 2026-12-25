using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// The reasons of issues read the rows of the template in proportion to them: the row a formula stands in is not searched from the first row for
/// each formula and each issue. Counted, not timed.
/// </summary>
public sealed class CalculationRejectionReasonsRowSearchTests(ITestOutputHelper output)
{
    private const long DocumentId = 700;
    private const long InstanceId = 7001;
    private const int TemplateVersionId = 12;
    private const int MethodologyId = 9;
    private const int MethodologyVersionId = 4;
    private static readonly PeriodKey Period = new(202601);
    private static readonly DateTime Now = new(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>One issue in each row, and a formula in each row: of the row, as the template screen makes it, or of one cell.</summary>
    [Theory]
    [InlineData(FormulaScope.Row)]
    [InlineData(FormulaScope.Cell)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Four_times_the_issues_and_formulas_read_four_times_the_rows(FormulaScope scope)
    {
        var small = await ReadsOf(20, scope);
        var large = await ReadsOf(80, scope);
        output.WriteLine($"{scope}: {small} rows read for 20 issues and formulas, {large} for 80");

        Assert.True(small > 0, "Nothing is counted.");
        Assert.True(large <= 4 * small, $"{large} rows read for 80 issues and formulas, {small} for 20.");
    }

    private static async Task<long> ReadsOf(int rowCount, FormulaScope scope)
    {
        var template = new TemplateBuilder { TemplateVersionId = TemplateVersionId };
        var table = template.Table(template.Sheet("S"), "T", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        var odd = template.Column(table, "Odd");
        var even = template.Column(table, "Even");
        var result = template.Column(table, "Result", CellDataType.Formula);
        for (var r = 1; r <= rowCount; r++)
        {
            var row = template.Row(table, Key(r), r);
            template.Formula(
                table, r % 2 == 0 ? "[Even] + 1" : "[Odd] + 1", scope, scope == FormulaScope.Cell ? result : null, row);
        }

        var snapshot = template.Build();
        var ids = Enumerable.Range(1, rowCount).ToDictionary(Key, r => 20000L + r);

        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new TableInstanceRef(InstanceId, DocumentId, table.Id, TemplateVersionId, Period.Value)]);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>> { [InstanceId] = ids });
        var cells = Substitute.For<ICellStore>();
        cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<CellAddress, CellValueData>());
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(DocumentId, Period.Value, Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        var version = new MethodologyVersion(MethodologyId, "1.0", CalculationLevel.Configuration, 1, Now);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(version, MethodologyVersionId);
        var formula = version.AddFormula(EcrCode.Create("OUT"), "@Result * 2", FormulaResultType.Number, null);
        version.Publish(publishedByUserId: 2, "test", new DateOnly(2024, 1, 1), testsPassed: true, Now);
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([version]);
        methodologies.GetRulesAsync(MethodologyVersionId, Arg.Any<CancellationToken>()).Returns([]);
        methodologies.GetFormulasAsync(MethodologyVersionId, Arg.Any<CancellationToken>()).Returns([formula]);
        methodologies.GetLibraryContentsAsync(MethodologyVersionId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns([]);

        var issues = ids.Keys
            .Select((key, i) => new CalculationIssueRow(
                table.Id, table.Code, null, i + 1, key, ICalculationIssueStore.MissingInputs, "M", Now, MethodologyId))
            .ToList();

        var read = CountedList<RowDef>.Into(table, "_rows");
        var reasons = await new CalculationRejectionReasons(
                rows, cells, metadata, periods, methodologies, new RealFormulaEngine(), columnMapper: null)
            .BuildAsync(DocumentId, Period, null, issues, _ => true, (_, _) => true, CancellationToken.None);
        var reads = read.Reads;

        // Each row names the empty input of the formula of its own row: fewer rows read must give the same answer.
        Assert.Equal(rowCount, reasons.Count);
        for (var r = 1; r <= rowCount; r++)
        {
            Assert.Equal(
                [(r % 2 == 0 ? even : odd).Code], reasons[(table.Id, Key(r), MethodologyId)].Columns.Select(c => c.Code));
        }

        return reads;
    }

    private static string Key(int row) => "R" + row.ToString(CultureInfo.InvariantCulture);
}
