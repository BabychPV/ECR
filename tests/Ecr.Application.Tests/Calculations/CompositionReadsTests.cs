// tests/Ecr.Application.Tests/Calculations/CompositionReadsTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>What a run keeps of the wrong gas compositions it has read. Invented registries.</summary>
public sealed class CompositionReadsTests
{
    private const string Cases = "TEST_CASE";
    private const string Rows = "TEST_SHARE";
    private const long Low = 2;

    [Fact]
    public void Composition_is_reported_with_the_first_row_that_read_it_and_not_again()
    {
        var reads = new CompositionReads(Registries(0.5m));
        var watched = reads.Watch(Snapshot());

        Assert.Empty(reads.TakeNew());
        watched.FindReferencing(Rows, "CASE", Low);
        watched.FindReferencing(Rows, "CASE", Low);
        Assert.Equal([(Low, 95m)], reads.TakeNew());

        watched.FindReferencing(Rows, "CASE", Low);
        Assert.Empty(reads.TakeNew());
    }

    [Fact]
    public void Another_tolerance_is_looked_at_again_in_the_same_snapshot()
    {
        var snapshot = Snapshot();

        Assert.NotSame(snapshot, new CompositionReads(Registries(0.5m)).Watch(snapshot));
        Assert.Same(snapshot, new CompositionReads(Registries(10m)).Watch(snapshot));
        Assert.NotSame(snapshot, new CompositionReads(Registries(0.5m)).Watch(snapshot));
    }

    [Fact]
    public void Compositions_of_a_table_are_named_up_to_the_limit_and_the_rest_are_counted()
    {
        var many = CompositionRead.MaxNamedPerTable + 3;
        List<CompositionRead> reads = [];
        for (var row = many; row >= 1; row--)
        {
            // Two methodologies of one table read the same compositions; the second table reads one of them.
            reads.Add(new CompositionRead(new RejectedRow(10, row, "R" + row, 900, 7), row, 95m));
            reads.Add(new CompositionRead(new RejectedRow(10, row, "R" + row, 900, 8), row, 95m));
        }

        reads.Add(new CompositionRead(new RejectedRow(11, 1, "R1", 900, 7), 1, 95m));
        var profile = new ModuleProfile();

        profile.RecordCompositionReads(reads);

        var kept = profile.CompositionReads;
        Assert.Equal(CompositionRead.MaxNamedPerTable + 2, kept.Count);
        Assert.Equal(Enumerable.Range(1, CompositionRead.MaxNamedPerTable).Select(n => (long?)n), kept.Take(CompositionRead.MaxNamedPerTable).Select(r => r.CaseEntryId));
        var rest = kept[CompositionRead.MaxNamedPerTable];
        Assert.Equal((10L, null, 3), (rest.Row.TableInstanceId, rest.CaseEntryId, rest.Count));
        Assert.Equal((11L, 1L, 1), (kept[^1].Row.TableInstanceId, kept[^1].CaseEntryId, kept[^1].Count));
    }

    [Theory]
    [InlineData("95", "95")]
    [InlineData("99.1234567", "99.123457")]
    [InlineData("0", "0")]
    [InlineData("-79228162514264337593543950335", "-7.9228163E+28", false)]
    public void Stored_sum_fits_its_column_and_is_read_back(string sum, string stored, bool fits = true)
    {
        var read = new CompositionRead(
            new RejectedRow(10, 1, string.Empty), Low, decimal.Parse(sum, System.Globalization.CultureInfo.InvariantCulture));

        var issue = CompositionIssues.ToStore(read);

        Assert.Equal(stored, issue.ErrorCode);
        Assert.True(issue.ErrorCode!.Length <= 16);
        Assert.Equal(CalculationIssue.OtherCompositions, issue.RowKey);
        var row = new CalculationIssueRow(
            1, "T1", null, 1, "R1", issue.Kind!, "M1", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            StepCode: issue.StepCode, ErrorCode: issue.ErrorCode, AffectedCount: issue.AffectedCount);
        var found = Assert.Single(CompositionIssues.OfMonth([row], 202601)!);
        Assert.Equal(Low, found.CaseEntryId);

        // The smallest decimal rounded to eight digits is below it: the composition is named without its sum.
        decimal? back = fits
            ? decimal.Parse(stored, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)
            : null;
        Assert.Equal(back, found.Sum);
    }

    private static GasRegistriesWithSumCheck Registries(decimal tolerance)
        => new(new GasRegistryIds(1, 2, 3, 4), new GasSumCheckDto(Cases, "SUM", tolerance, 90m), Rows);

    private static InMemoryRegistrySnapshot Snapshot()
        => new InMemoryRegistrySnapshot()
            .AddRegistry(Cases, ["CASE_NAME"])
            .AddRegistry(Rows, ["CASE", "COMPONENT", "MOL_PCT"], ["CASE", "COMPONENT"], ["CASE", "COMPONENT"])
            .AddEntry(Cases, Low, "C2")
            .AddEntry(Rows, 201, "R201", new Dictionary<string, ExpressionValue>
            {
                ["CASE"] = ExpressionValue.Number(Low),
                ["COMPONENT"] = ExpressionValue.Number(50),
                ["MOL_PCT"] = ExpressionValue.Number(95m),
            });
}
