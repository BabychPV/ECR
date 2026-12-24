// tests/Ecr.Calculations.Tests/Scripting/MonthResultLinkTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ms-bindings-month-metadata: month columns of a result with codes of another scheme (<c>JAN_RES</c>, <c>FEB_RES</c>) that the
/// template links to the output name. The calculation must treat them as it treats <c>Res_M01</c>, <c>Res_M02</c>.
/// </summary>
public sealed class MonthResultLinkTests
{
    private const int Source = 99;

    /// <summary>A script reads the result of another month; both schemes give the same number.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    [InlineData("Res_M01", "Res_M02", false)]
    [InlineData("JAN_RES", "FEB_RES", true)]
    public async Task A_result_of_another_month_is_read_whatever_the_codes(string january, string february, bool linked)
    {
        var stand = Stand("rows from T1;\noutput Y: kg = row.Res[2] * 2;", january, february, linked);
        stand.Results.ReadCurrentAsync(ScriptStand.DocumentId, ScriptStand.PeriodValue, Arg.Any<CancellationToken>())
            .Returns([new CalculationResultRow(9901, "R1", "X", 7m, 1, null, stand.Main.InstanceId)]);

        var (output, _) = await stand.RunAsync("R1");

        Assert.Equal(14m, ScriptStand.Value(output, "Y"));
    }

    /// <summary>The run knows that the methodology of the read result goes first.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    [InlineData("Res_M01", "Res_M02", false)]
    [InlineData("JAN_RES", "FEB_RES", true)]
    public async Task The_order_of_the_run_sees_the_read_result(string january, string february, bool linked)
    {
        var stand = Stand("rows from T1;\noutput Y: kg = row.Res[2];", january, february, linked);

        var reads = await stand.Module.ReadsBindingsAsync(
            stand.Methodology, stand.Main.InstanceId, new DateOnly(2099, 1, 31), CancellationToken.None);

        Assert.Equal((Source, stand.Main.InstanceId), Assert.Single(reads));
    }

    /// <summary>
    /// The calculation reads a month by the rule of the publication: a column linked to another name is not taken by its code (M1),
    /// and a name with a link is not completed by the usual codes (M2).
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    [InlineData("Other", 2, "Res_M02")]
    [InlineData("Res", 1, "Res_M01")]
    public async Task A_column_the_template_does_not_give_to_the_name_is_not_read(string name, byte month, string column)
    {
        var stand = Stand("rows from T1;\noutput Y: kg = row.Res[2];", "Res_M01", "Res_M02", linked: false);
        stand.WithMonthAlias("T1", name, month, column);

        Assert.Empty(await stand.Module.ReadsBindingsAsync(
            stand.Methodology, stand.Main.InstanceId, new DateOnly(2099, 1, 31), CancellationToken.None));
    }

    /// <summary>
    /// Whether a row has data in a month is told by the entered month columns. A result is not entered: with it in the list a row
    /// without any data of the month would become a missing input.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    public async Task A_linked_result_does_not_count_as_data_of_the_month()
    {
        var stand = new ScriptStand("rows from T1;\noutput Y: kg = row.Hours;", NumericMode.Strict);
        stand.AddTable("T1")
            .Column("JAN_HOURS", month: 1)
            .Column("JAN_RES", CellDataType.Calculated, month: 1)
            .Row("R1", ("JAN_HOURS", 5m));
        stand.WithMonthAlias("T1", "Hours", 1, "JAN_HOURS").WithMonthAlias("T1", "Res", 1, "JAN_RES");

        var input = await stand.InputAsync("R1");

        Assert.Equal("Hours", Assert.Single(input.ActivityAliases!));
    }

    /// <summary>
    /// ms-script-alias-month-result: a result read through a table alias gives its number. Without a month it does (the second
    /// case is the control); by month the same number must come.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-script-alias-month-result")]
    [InlineData("Res[2]", "Res_M02", (byte)2)]
    [InlineData("Total", "Total", null)]
    public async Task A_result_of_another_table_is_read_through_an_alias(string read, string column, byte? month)
    {
        var stand = AliasStand($"output Y: kg = Sum(G.{read});", column, month, out var instance);
        stand.Results.ReadCurrentAsync(ScriptStand.DocumentId, ScriptStand.PeriodValue, Arg.Any<CancellationToken>())
            .Returns([new CalculationResultRow(9901, "G1", "X", 7m, 1, null, instance)]);

        var (output, _) = await stand.RunAsync("R1");

        Assert.Equal(7m, ScriptStand.Value(output, "Y"));
    }

    /// <summary>ms-script-alias-month-result: the methodology of a result read through an alias goes first in the run.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-script-alias-month-result")]
    [InlineData("Res[2]", "Res_M02", (byte)2)]
    [InlineData("Total", "Total", null)]
    public async Task The_order_of_the_run_sees_a_result_read_through_an_alias(string read, string column, byte? month)
    {
        var stand = AliasStand($"output Y: kg = Sum(G.{read});", column, month, out var instance);

        var reads = await stand.Module.ReadsBindingsAsync(
            stand.Methodology, stand.Main.InstanceId, new DateOnly(2099, 1, 31), CancellationToken.None);

        Assert.Equal((Source, instance), Assert.Single(reads));
    }

    /// <summary>
    /// ms-script-alias-month-result: the refusal of <c>G.Res</c> without a month belongs to the publication. A version already
    /// published with it runs as before: the step says that there is no such value, it is not a silent zero.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-script-alias-month-result")]
    public async Task A_published_script_without_the_month_still_runs_and_says_so()
    {
        var stand = AliasStand("output Y: kg = Sum(G.Res);", "Res_M02", 2, out _);

        var (output, _) = await stand.RunAsync("R1");

        Assert.Empty(output.Values);
        Assert.Equal("#ARG", output.StepError!.ErrorCode);
    }

    private static ScriptStand AliasStand(string output, string column, byte? month, out long instance)
    {
        var stand = new ScriptStand("rows from T1;\ntable G = T2;\n" + output, NumericMode.Strict);
        stand.AddTable("T1").Column("A").Row("R1", ("A", 1m));
        var other = stand.AddTable("T2").Column("A").Column(column, CellDataType.Calculated, month: month).Row("G1", ("A", 1m));
        instance = other.InstanceId;
        stand.WithBinding(new ColumnResultBinding(other.TableDefId, stand.ColumnId("T2", column), Source, "X", "{}", [9901]));
        return stand;
    }

    private static ScriptStand Stand(string text, string january, string february, bool linked)
    {
        var stand = new ScriptStand(text, NumericMode.Strict);
        stand.AddTable("T1")
            .Column("A")
            .Column(january, CellDataType.Calculated, month: 1)
            .Column(february, CellDataType.Calculated, month: 2)
            .Row("R1", ("A", 1m));
        stand.WithBinding(new ColumnResultBinding(stand.Main.TableDefId, stand.ColumnId("T1", february), Source, "X", "{}", [9901]));
        return linked ? stand.WithMonthAlias("T1", "Res", 1, january).WithMonthAlias("T1", "Res", 2, february) : stand;
    }
}
