using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// fx-common-column-added-mid-year: a calculation of an open sheet reads a table of a sheet whose month was approved before a column with a
/// default was added. The approved month shows the column empty, so the calculation doesn't get the default either.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage4)]
[Trait("Requirement", "fx-common-column-added-mid-year")]
public sealed class LateColumnInputTests
{
    private const long Instance = 500;
    private const long Document = 700;
    private const int Version = 3;
    private const int Period = 202601;

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, null)]
    public async Task The_default_of_a_column_the_approved_month_does_not_have_is_no_input(bool late, int? expected)
    {
        var s = new Stand(late);

        var input = Assert.Single(await s.Builder.BuildAsync(Instance, ["R1"], new PeriodKey(Period), Descriptor(), CancellationToken.None));

        Assert.Equal(expected, input.Arguments.SingleOrDefault(a => a.ArgumentCode == "NEW")?.Value);
        Assert.Equal(7m, input.Arguments.Single(a => a.ArgumentCode == "OLD").Value);
    }

    /// <summary>The rows are chosen by the same cells, and the calculation takes them over from there.</summary>
    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, null)]
    public async Task The_same_cells_choose_the_rows(bool late, int? expected)
    {
        var s = new Stand(late);
        var outcome = await s.Resolver.MatchRowsDetailedAsync(71, Instance, CancellationToken.None);

        var input = Assert.Single(await s.Builder.BuildAsync(
            Instance, ["R1"], new PeriodKey(Period), Descriptor(), CancellationToken.None, outcome.Read));

        Assert.Equal(expected, input.Arguments.SingleOrDefault(a => a.ArgumentCode == "NEW")?.Value);
    }

    private static MethodologyDescriptor Descriptor()
        => new(
            MethodologyId: 8, MethodologyVersionId: 71, Code: "M", VersionNumber: "1.0.0.0", Level: CalculationLevel.Configuration,
            NumericMode: NumericMode.Legacy, CalendarMode: CalendarMode.Actual, TraceLevel: TraceLevel.Off);

    private sealed class Stand
    {
        public Stand(bool late)
        {
            var template = new TemplateBuilder { TemplateVersionId = Version };
            var table = template.Table(template.Sheet("S"), "T", layout: TableLayoutKind.PerPeriodInstance);
            var old = template.Column(table, "OLD");
            var added = template.Column(table, "NEW");
            added.SetPresentation("5", displayFormat: null, styleId: null);
            template.Row(table, "R1");

            var metadata = Substitute.For<IMetadataCache>();
            metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(template.Build());

            var rows = Substitute.For<IRowStore>();
            rows.ResolveTableInstanceAsync(Instance, Arg.Any<CancellationToken>())
                .Returns(new TableInstanceRef(Instance, Document, table.Id, Version, Period));
            rows.GetRowIdsAsync(Instance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, long> { ["R1"] = 1 });
            IReadOnlyList<LateColumnOfMonth> marks =
                late ? [new LateColumnOfMonth(Period, table.Id, SheetCopyId: null, added.Id, IsOncePerYear: false)] : [];
            rows.GetLateColumnsOfMonthsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(marks);

            var cells = Substitute.For<ICellStore>();
            cells.ReadSliceAsync(Instance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(
                [new CellRecord(new CellAddress(new PeriodKey(Period), 1, old.Id), table.Id, new CellValueData { ValueNumeric = 7m })]);

            var methodologies = Substitute.For<IMethodologyStore>();
            methodologies.GetRulesAsync(71, Arg.Any<CancellationToken>())
                .Returns([new MethodologyRule(71, EcrCode.Create("RULE"), "{}", priority: 10)]);

            var defaults = new ColumnDefaultValues(metadata, Substitute.For<IRegistryStore>());
            Builder = new CalculationInputBuilder(cells, metadata, rows, defaults);
            Resolver = new MethodologyResolver(methodologies, cells, rows, columnMapper: null, defaults: defaults);
        }

        public CalculationInputBuilder Builder { get; }

        public MethodologyResolver Resolver { get; }
    }
}
