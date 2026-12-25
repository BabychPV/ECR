// tests/Ecr.Application.Tests/Documents/PatchCellsTests.RequiredInputsOfRowFormula.cs
using Ecr.Application.Documents.RequiredInputs;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

public sealed partial class PatchCellsTests
{
    /// <summary>
    /// The script reads Category. In R1 a formula of the row writes it, so nobody can fill it there and it is not asked for; in R2 it is an input.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "row-formula-readers")]
    public async Task An_input_that_a_formula_of_the_row_writes_is_asked_for_only_in_the_other_rows()
    {
        WithMethodology(
            RequiredInputSeverity.Block, categoryType: CellDataType.Decimal, engine: MethodologyEngine.Script, requiredColumnId: VolumeColumnId,
            rowMode: TableRowMode.Fixed);
        var versionId = _lastMethodology.Version.Id;
        _methodologies.GetReadFieldsOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<MethodologyReadFieldInfo>>(
                          [new(versionId, "", false), new(versionId, "Category", false), new(versionId, "Volume", false)]));
        var snapshot = await _metadata.GetAsync(2, CancellationToken.None);
        var table = snapshot.Sheets[0].Tables[0];
        var row = new RowDef(
            table.Id, RowKey.Create("R1"), 1, new LocalizedText(new Dictionary<string, string> { ["en"] = "R1" }), RowKind.Item);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(row, 501);
        table.AddRow(row);
        var formula = new FormulaDef(table.Id, FormulaScope.Row, "1+1", ExpressionDialect.Template);
        formula.AssignRow(row.Id);
        table.AddFormula(formula);

        var plan = await new RequiredInputsScanner(_methodologies, _periods).PlanAsync(700, Period, 2, table, CancellationToken.None);
        CellRecord[] cells =
        [
            Cell(1, VolumeColumnId, new CellValueData { ValueNumeric = 5m }),
            Cell(2, VolumeColumnId, new CellValueData { ValueNumeric = 5m }),
        ];
        var asked = RequiredInputsScanner.Scan(
                plan!, table, snapshot.ColumnsById, cells, new Dictionary<string, long>(StringComparer.Ordinal) { ["R1"] = 1, ["R2"] = 2 }, "en")
            .Where(m => m.ColumnCode == "Category")
            .Select(m => m.RowKey);

        Assert.Equal(["R2"], asked);
    }
}
