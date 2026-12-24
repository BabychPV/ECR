// tests/Ecr.Calculations.Tests/Scripting/ScriptPreviewMonthColumnsTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// months-by-data: the preview of a script shows the inputs the script reads by month (<c>row.Volume[2]</c>). Which columns these
/// are is told by the links of the template, not by a code that starts with <c>Volume_M</c>.
/// </summary>
public sealed class ScriptPreviewMonthColumnsTests
{
    /// <summary>The script reads February; a person sees the number it was calculated from, whatever the code of the column.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "months-by-data")]
    [InlineData("Volume_M02", false)]
    [InlineData("FebVolume", true)]
    [InlineData("Quantity_M05", true)]
    public async Task The_preview_shows_the_input_of_the_month_whatever_its_code(string february, bool linked)
    {
        var stand = new ScriptStand("rows from T1;\noutput Y: kg = row.Volume[2] * 2;", NumericMode.Strict);
        stand.AddTable("T1").Column("A").Column(february, month: 2).Row("R1", ("A", 1m), (february, 7m));
        if (linked)
        {
            stand.WithMonthAlias("T1", "Volume", 2, february);
        }

        var row = await PreviewAsync(stand);

        Assert.Equal("14", row.Values.Single(v => v.Name == "Y").Text);
        Assert.Contains((february, (decimal?)7m), row.Inputs!.Select(i => (i.Name, i.Value)));
    }

    /// <summary>A column the script does not read is not shown as its input: the beginning of the code proves nothing.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "months-by-data")]
    [InlineData("Density", null, null)]
    [InlineData("Volume_Max", null, null)]
    [InlineData("Volume_M03", (byte)3, "Density")]
    public async Task The_preview_does_not_show_a_column_the_script_does_not_read(string other, byte? month, string? linkedTo)
    {
        var stand = new ScriptStand("rows from T1;\noutput Y: kg = row.Volume[2] * 2;", NumericMode.Strict);
        stand.AddTable("T1").Column("Volume_M02", month: 2).Column(other, month: month).Row("R1", ("Volume_M02", 7m), (other, 99m));
        if (linkedTo is not null)
        {
            stand.WithMonthAlias("T1", linkedTo, month!.Value, other);
        }

        var row = await PreviewAsync(stand);

        Assert.DoesNotContain(other, row.Inputs!.Select(i => i.Name));
    }

    private static async Task<ScriptPreviewRow> PreviewAsync(ScriptStand stand)
    {
        var result = await stand.PreviewRunner().RunAsync(
            new ScriptPreviewRequest(
                ScriptStand.VersionId, stand.Text, ScriptStand.DocumentId, ScriptStand.PeriodValue, TableInstanceId: null, MaxRows: 50),
            CancellationToken.None);
        return Assert.Single(Assert.Single(result.Tables).Rows);
    }
}
