// tests/Ecr.Application.Tests/Documents/RowCalculationStatusReadersTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalculationYear;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ R3 F2: the two server readers of the stored row outcomes — the inspector («counted by / not counted by», AC-8) and the
/// results export («Calculation status» sheet, inactive rows kept, AC-9) — fold them by the same rule.
/// </summary>
/// <remarks>
/// Mutations (build OK): in <c>RowCalculationStatusRule.Of</c> return <c>Calculated</c> whenever something is counted — the
/// «Partly» assertions are red; skip excluded lines in <c>CalculationYearWorkbook.StatusSheet</c> — the inactive line is
/// missing, red.
/// </remarks>
public sealed class RowCalculationStatusReadersTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC8")]
    public void Інспектор_рядка_каже_ким_враховано_і_ким_ні_з_причиною()
    {
        var dto = GetRowCalculationStatusHandler.From(
        [
            new RowStatusRow(10, "R1", 1, "FUEL_COMB", RowCalculationReason.Counted, 5),
            new RowStatusRow(10, "R1", 2, "FLARING", RowCalculationReason.ExcludedInactive, 5),
            new RowStatusRow(10, "R1", 3, "VENTING", RowCalculationReason.ExcludedEmptyStatus, 5),
        ]);

        Assert.Equal("Partly", dto.Status);
        Assert.Equal("Partly", dto.StatusLabel);
        Assert.Equal(["FUEL_COMB"], dto.CountedBy.Select(m => m.Code));
        Assert.Equal([("FLARING", "inactive"), ("VENTING", "emptyStatus")], dto.NotCountedBy.Select(m => (m.Code, m.Reason!)));

        var inactive = GetRowCalculationStatusHandler.From([new RowStatusRow(10, "R2", 2, "FLARING", RowCalculationReason.ExcludedInactive, 5)]);
        Assert.Equal("NotCalculatedInactive", inactive.Status);
        Assert.Equal("Not calculated — inactive", inactive.StatusLabel);

        var none = GetRowCalculationStatusHandler.From([]);
        Assert.Null(none.Status);
        Assert.Empty(none.CountedBy);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC9")]
    public void Експорт_має_колонку_Calculation_status_і_лишає_неактивні_рядки()
    {
        var view = new CalculationYearViewDto(
            96, 2026,
            [.. Enumerable.Range(1, 12).Select(m => new CalculationYearMonthDto(m, 202600 + m, "open", "current", null))],
            [new CalculationYearTableDto(1, "S03", Text("Stationary"), null, 7, "T3_00", Text("Equipment"))],
            [new CalculationYearEquipmentDto(0, "R1", null, "Boiler 1", "B-1")], [], [], [], [], [], FreshnessHidden: false);
        RowStatusYearLine Line(string row, string methodology, RowCalculationReason reason)
            => new(202601, 7, null, "S03", "T3_00", row, methodology, reason);

        var sheets = CalculationYearWorkbook.Sheets(
            view, new CalculationYearExportSpec(2026, "pivot", null), "en",
            [
                Line("R1", "FUEL_COMB", RowCalculationReason.Counted),
                Line("R2", "FUEL_COMB", RowCalculationReason.ExcludedInactive),
                Line("R3", "FUEL_COMB", RowCalculationReason.ExcludedEmptyStatus),
            ]);

        var status = sheets[2];
        Assert.Equal("Calculation status", status.SheetName);
        Assert.Contains(status.Columns, c => c.Header == "Calculation status");
        Assert.Equal(
            [
                ["Stationary", "T3_00 Equipment", "Boiler 1", "B-1", "R1", "2026-01", "Calculated", "FUEL_COMB", ""],
                ["Stationary", "T3_00 Equipment", "", "", "R2", "2026-01", "Not calculated — inactive", "", "FUEL_COMB (inactive)"],
                ["Stationary", "T3_00 Equipment", "", "", "R3", "2026-01", "Not calculated — empty status", "", "FUEL_COMB (empty status)"],
            ],
            status.Rows.Select(r => r.ToArray()).ToList());

        // Without stored outcomes the book is as before (two sheets).
        Assert.Equal(2, CalculationYearWorkbook.Sheets(view, new CalculationYearExportSpec(2026, "pivot", null), "en").Count);
    }

    /// <remarks>Mutation (build OK): do not pass <c>spec.Filter</c> / the narrowed rows to <c>StatusSheet</c> — red.</remarks>
    [Theory]
    [InlineData(null, null, null, null, "R1,R2")]
    [InlineData(1, null, null, null, "R1")]
    [InlineData(null, "FLARING", null, null, "R2")]
    [InlineData(null, null, "boiler", null, "R1")]
    [InlineData(null, null, null, "CO2", "")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC9")]
    public void Аркуш_статусів_тримається_фільтра_експорту(int? sheet, string? methodology, string? query, string? substance, string expected)
    {
        var view = new CalculationYearViewDto(
            96, 2026,
            [.. Enumerable.Range(1, 12).Select(m => new CalculationYearMonthDto(m, 202600 + m, "open", "current", null))],
            [new CalculationYearTableDto(1, "S03", Text("Stationary"), null, 7, "T3_00", Text("Equipment"))],
            [new CalculationYearEquipmentDto(0, "R1", null, "Boiler 1", "B-1")], [], [], [], [], [], FreshnessHidden: false);

        var status = CalculationYearWorkbook.Sheets(
            view, new CalculationYearExportSpec(2026, "pivot", null, new CalculationYearFilter(query, sheet, methodology, substance)), "en",
            [
                new RowStatusYearLine(202601, 7, null, "S03", "T3_00", "R1", "FUEL_COMB", RowCalculationReason.Counted, 24, 1),
                new RowStatusYearLine(202601, 8, null, "S04", "T4_01", "R2", "FLARING", RowCalculationReason.ExcludedInactive, 24, 2),
            ])[2];

        Assert.Equal(expected, string.Join(',', status.Rows.Select(r => r[4])));
    }

    private static LocalizedText Text(string en) => new(new Dictionary<string, string> { ["en"] = en });
}
