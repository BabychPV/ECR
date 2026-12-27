using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F200: a person may divide a calculated number between the permits of its month. The report uses the parts only while they give the number of
/// today; when it changes, the number goes whole to the permit of the last day again and <c>PartState</c> says so. Nothing is divided by days.
/// </summary>
public sealed partial class DocumentCellsByPermitViewTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task A_calculated_number_is_divided_while_its_parts_give_it_live_and_in_the_archive()
    {
        var kit = await CalculatedAsync();
        await DivideAsync(kit, "R1", 4m, 6m);
        string[] divided = [$"{kit.A}|1|1|4|1|Valid", $"{kit.B}|1|2|6|1|Valid"];
        string[] whole = [$"{kit.B}|0||12|1|OutOfDate"];

        Assert.Equal(divided, await CalcAsync(kit, "R1"));
        Assert.Equal(["48"], await LinesAsync($"SELECT SUM(ValueNumeric) FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId}"));

        // Calculated again: the parts of the earlier number are not the report's any more; the sum stays that of the table.
        await NumberAsync(kit, "R1", 12m);
        Assert.Equal(whole, await CalcAsync(kit, "R1"));
        Assert.Equal(["50"], await LinesAsync($"SELECT SUM(ValueNumeric) FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId}"));

        // The number has returned, and with it the parts.
        await NumberAsync(kit, "R1", 10m);
        Assert.Equal(divided, await CalcAsync(kit, "R1"));

        try
        {
            await CopyToArchiveAsync(kit);
            await RemoveLiveAsync(kit);
            Assert.Equal(divided, await CalcAsync(kit, "R1"));
            await QueryAsync($"UPDATE arc.CellValue SET ValueNumeric = 12 WHERE ColumnDefId = {kit.Col["CALC"]} AND ValueNumeric = 10;");
            Assert.Equal(whole, await CalcAsync(kit, "R1"));
        }
        finally
        {
            await RemoveArchivedAsync(kit);
        }
    }

    /// <summary>A manual number in place of the formula's is still the number of a formula column: parts of the earlier one do not stand for it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task A_manual_number_over_a_divided_formula_is_whole_live_and_in_the_archive()
    {
        var kit = await CalculatedAsync();
        await DivideAsync(kit, "R1", 4m, 6m);
        await NumberAsync(kit, "R1", 20m);
        await QueryAsync($"UPDATE doc.CellValue SET IsCalculated = 0 WHERE ColumnDefId = {kit.Col["CALC"]};");
        string[] whole = [$"{kit.B}|0||20|0|OutOfDate"];

        Assert.Equal(whole, await CalcAsync(kit, "R1"));
        try
        {
            await CopyToArchiveAsync(kit);
            await RemoveLiveAsync(kit);
            Assert.Equal(whole, await CalcAsync(kit, "R1"));
        }
        finally
        {
            await RemoveArchivedAsync(kit);
        }
    }

    /// <summary>A part is missing: the calculated number stays whole. The month is not shared (R2): old parts mean nothing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task Parts_that_do_not_make_a_calculated_number_leave_it_whole()
    {
        var kit = await CalculatedAsync();
        await DivideAsync(kit, "R1", 10m, null);
        await DivideAsync(kit, "R2", 8m, 12m);

        Assert.Equal([$"{kit.B}|0||10|1|OutOfDate"], await CalcAsync(kit, "R1"));
        Assert.Equal([$"{kit.A}|0||20|1|None"], await CalcAsync(kit, "R2"));
        Assert.Equal([$"{kit.A}|0||5|1|None"], await CalcAsync(kit, "R3"));
    }

    /// <summary>Typed cells follow the rule they had: every part entered divides the cell, whatever the parts give; a part missing leaves it whole.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F200")]
    public async Task Typed_cells_are_divided_by_the_rule_they_had()
    {
        var kit = await CalculatedAsync();
        Task<List<string>> TypedAsync(string view)
            => LinesAsync($"SELECT PermitId, IsPart, PartNo, ValueNumeric, IsCalculated FROM rpt.{view} WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'Q' ORDER BY PartNo");

        string[] divided = [$"{kit.A}|1|1|1.5|0", $"{kit.B}|1|2|2.5|0"];
        Assert.Equal(divided, await TypedAsync("v_DocumentCellsByPermit"));
        Assert.Equal(divided, await TypedAsync("v_DocumentNumbersByPermit"));

        await QueryAsync($"UPDATE doc.CellValue SET ValueNumeric = 9 WHERE ColumnDefId = {kit.Col["Q"]};");
        Assert.Equal(divided, await TypedAsync("v_DocumentCellsByPermit"));

        await QueryAsync($"UPDATE doc.CellPermitPart SET ValueNumeric = NULL WHERE ColumnDefId = {kit.Col["Q"]} AND PartNo = 2;");
        Assert.Equal([$"{kit.B}|0||9|0"], await TypedAsync("v_DocumentCellsByPermit"));
        Assert.Equal(["None"], await LinesAsync($"SELECT PartState FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'Q'"));
    }

    private Task DivideAsync(Kit kit, string rowKey, decimal? a, decimal? b)
        => PartsAsync(kit, kit.T, rowKey, kit.Col["CALC"], Period,
            (kit.A, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), a), (kit.B, new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 31), b));

    private async Task NumberAsync(Kit kit, string rowKey, decimal value)
        => await QueryAsync($"""
            UPDATE c SET ValueNumeric = {value} FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
             WHERE c.ColumnDefId = {kit.Col["CALC"]} AND r.RowKey = N'{rowKey}';
            """);

    private Task<List<string>> CalcAsync(Kit kit, string rowKey)
        => LinesAsync($"""
            SELECT PermitId, IsPart, PartNo, ValueNumeric, IsCalculated, PartState FROM rpt.v_DocumentNumbersByPermit
             WHERE DocumentId = {kit.DocumentId} AND ColumnCode = N'CALC' AND RowKey = N'{rowKey}' ORDER BY PartNo
            """);
}
