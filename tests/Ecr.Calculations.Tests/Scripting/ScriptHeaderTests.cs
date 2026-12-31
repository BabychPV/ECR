using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>F400, portion 7: a script reads the header of its own document as a formula of the template does.</summary>
public sealed class ScriptHeaderTests
{
    private static ScriptStand Stand(string outputs, decimal? factor = 7m, string before = "")
    {
        var stand = new ScriptStand(before + "rows from T1;\n" + outputs).WithHeader("FACTOR", factor);
        stand.AddTable("T1").Column("A").Column("FACTOR").Row("R1", ("A", 2m), ("FACTOR", 100m)).Row("R2", ("A", 3m));
        return stand;
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    [InlineData("output O: kg = row.A * header.FACTOR;", 14)]
    [InlineData("output O: kg = row.A * header.Factor;", 14)]
    [InlineData("var f = header.FACTOR;\noutput O: kg = row.A * f;", 14)]
    [InlineData("function times(x) = x * header.FACTOR;\noutput O: kg = times(row.A);", 14)]
    [InlineData("if (header.FACTOR > 5) { output O: kg = 1; } else { output O: kg = 2; }", 1)]
    [InlineData("output O: kg = row.FACTOR + header.FACTOR;", 107)]
    public async Task A_field_of_the_header_is_read_everywhere(string outputs, int expected)
    {
        var (output, _) = await Stand(outputs).RunAsync();

        Assert.Null(output.StepError);
        Assert.Equal(expected, Assert.Single(output.Values).Value);
        Assert.Empty(output.MissingArguments ?? []);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    public async Task A_library_reads_the_header_of_the_document_that_is_calculated()
    {
        var stand = Stand("output O: kg = LIB.share(row.A);", before: "import LIB;\n").WithLibrary("LIB", 8001, "function share(x) = x * header.FACTOR;");

        var (output, _) = await stand.RunAsync();

        Assert.Equal(14m, Assert.Single(output.Values).Value);
    }

    /// <summary>An empty field gives no number and is named; a field that this branch did not read is not.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    [InlineData("output O: kg = row.A * header.FACTOR;", "header.FACTOR", 0)]
    [InlineData("if (row.A > 100) { output O: kg = header.FACTOR; } else { output O: kg = row.A; }", null, 1)]
    public async Task An_empty_field_is_told_where_it_was_read(string outputs, string? missing, int values)
    {
        var (output, _) = await Stand(outputs, factor: null).RunAsync();

        Assert.Null(output.StepError);
        Assert.Equal(values, output.Values.Count);
        Assert.Equal(missing is null ? [] : [missing], output.MissingArguments ?? []);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    public async Task A_field_the_template_does_not_have_is_an_error()
    {
        var (output, _) = await Stand("output O: kg = header.NOWHERE;").RunAsync();

        Assert.Equal(ExpressionErrors.BadReference, output.StepError?.ErrorCode);
    }

    /// <summary>One question for a binding whatever the number of rows, none when nothing reads the header; the next month asks again.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    [InlineData("output O: kg = row.A * header.FACTOR;", 1, 1)]
    [InlineData("output O: kg = row.A * header.FACTOR;", 1000, 1)]
    [InlineData("output O: kg = row.A;", 1000, 0)]
    public async Task The_header_is_asked_for_once(string outputs, int rows, int asked)
    {
        var stand = new ScriptStand("rows from T1;\n" + outputs).WithHeader("FACTOR", 7m);
        var table = stand.AddTable("T1").Column("A");
        for (var i = 1; i <= rows; i++)
        {
            table.Row($"R{i}", ("A", 1m));
        }

        var period = new PeriodKey(ScriptStand.PeriodValue);
        for (var month = 1; month <= 2; month++)
        {
            var context = await stand.Module.PrepareAsync(stand.Methodology, ScriptStand.DocumentId, period, CancellationToken.None);
            foreach (var row in Enumerable.Range(1, Math.Min(rows, 50)))
            {
                _ = await stand.Module.ExecuteAsync(context, await stand.InputAsync($"R{row}"), CancellationToken.None);
            }

            await stand.Headers.Received(asked * month).GetExpressionValuesAsync(ScriptStand.DocumentId, Arg.Any<CancellationToken>());
        }
    }

    /// <summary>Two methodologies of one pass over the document share the answer.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    public async Task Methodologies_of_one_pass_share_the_header()
    {
        var stand = Stand("output O: kg = row.A * header.FACTOR;");
        var period = new PeriodKey(ScriptStand.PeriodValue);
        var reads = new MethodologyPhaseReadCache(1_000_000);
        for (var binding = 0; binding < 2; binding++)
        {
            var context = await stand.Module.PrepareAsync(stand.Methodology, ScriptStand.DocumentId, period, CancellationToken.None);
            ((ScriptRuntime)context.ScriptRuntime!).UsePhaseReads(reads, stand.Resolver);
            var output = await stand.Module.ExecuteAsync(context, await stand.InputAsync("R1"), CancellationToken.None);
            Assert.Equal(14m, Assert.Single(output.Values).Value);
        }

        await stand.Headers.Received(1).GetExpressionValuesAsync(ScriptStand.DocumentId, Arg.Any<CancellationToken>());
    }

    /// <summary>An event of PI has no document: an error, and nobody is asked.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    public async Task Without_a_document_there_is_no_header()
    {
        var stand = Stand("output O: kg = row.A * header.FACTOR;");
        var input = await stand.InputAsync("R1");
        var context = await stand.Module.PrepareAsync(
            stand.Methodology, ScriptStand.DocumentId, new PeriodKey(ScriptStand.PeriodValue), null,
            new ScriptPrepareOptions { PeriodBounds = new PeriodBounds(new DateOnly(2099, 1, 1), new DateOnly(2099, 1, 31)) },
            CancellationToken.None);

        var output = await stand.Module.ExecuteAsync(context, input, CancellationToken.None);

        Assert.Equal(ExpressionErrors.BadReference, output.StepError?.ErrorCode);
        await stand.Headers.DidNotReceive().GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    public async Task The_trace_names_the_field_and_its_value()
    {
        var (output, _) = await Stand("output O: kg = row.A * header.FACTOR;").RunAsync();

        using var detail = JsonDocument.Parse(output.Trace.First(s => s.StepCode == "O" && s.Detail is not null).Detail!);
        var header = Assert.Single(detail.RootElement.GetProperty("inputs").EnumerateArray(), i => i.GetProperty("kind").GetString() == "header");
        Assert.Equal(("header.FACTOR", "7"), (header.GetProperty("code").GetString(), header.GetProperty("value").ToString()));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-7")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_preview_shows_what_a_run_would_give(bool filled)
    {
        var stand = Stand("output O: kg = row.A * header.FACTOR;", filled ? 7m : null);

        var result = await stand.PreviewRunner().RunAsync(
            new ScriptPreviewRequest(
                ScriptStand.VersionId, stand.Text, ScriptStand.DocumentId, ScriptStand.PeriodValue, TableInstanceId: null, MaxRows: 1),
            CancellationToken.None);

        var row = Assert.Single(Assert.Single(result.Tables).Rows);
        Assert.Equal(filled ? [] : ["header.FACTOR"], row.Missing ?? []);
        Assert.Equal(filled, row.Values.Any(v => v.Name == "O" && v.Text.StartsWith("14", StringComparison.Ordinal)));
    }
}
