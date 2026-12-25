// tests/Ecr.Application.Tests/Documents/VersionMigrationLateColumnsTests.cs
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Permits.Validity;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// fx-common-column-added-mid-year: which columns of the target version the plan calls late (an approval made before the move doesn't
/// cover them), and that such a column alone doesn't touch a sheet with approved months, also with a default value.
/// </summary>
public sealed class VersionMigrationLateColumnsTests
{
    private const int SourceSheet = 110;
    private const int TargetSheet = 210;

    private const string Requirement = "fx-common-column-added-mid-year";

    [Theory]
    [InlineData(null, false)]
    [InlineData("5", false)]
    [InlineData("5", true)]
    [Trait("Requirement", Requirement)]
    public void An_entered_column_is_late_and_touches_nothing(string? defaultValue, bool hidden)
    {
        var plan = Plan(target: [new("A"), new("NEW", Default: defaultValue, Hidden: hidden)]);

        var late = Assert.Single(plan.LateColumns);
        Assert.Equal((TargetSheet, "S1.T.NEW"), (late.SheetDefId, late.Path));
        Assert.Equal(Id(TargetSheet, 2), late.ColumnDefId);
        Assert.Empty(plan.TouchedSheets);
        Assert.Contains(plan.Items, i => i.Kind == "Added" && i.Path == "S1.T.NEW");
    }

    /// <summary>The default of a row for the new column is a part of the new column, the one for an old column is not.</summary>
    [Theory]
    [InlineData("NEW", false)]
    [InlineData("A", true)]
    [Trait("Requirement", Requirement)]
    public void A_default_of_a_row_touches_the_sheet_only_for_an_old_column(string column, bool touched)
    {
        var plan = Plan(target: [new("A"), new("NEW")], targetRowDefaults: new() { [column] = "7" });

        Assert.Single(plan.LateColumns);
        Assert.Equal(touched ? [SourceSheet] : Array.Empty<int>(), plan.TouchedSheets);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Defaults_of_a_row_for_the_new_and_an_old_column_together_touch_the_sheet()
        => Assert.Equal(
            [SourceSheet],
            Plan(target: [new("A"), new("NEW")], targetRowDefaults: new() { ["NEW"] = "7", ["A"] = "7" }).TouchedSheets);

    /// <summary>Another default of a column both versions have is not excused by a new column next to it.</summary>
    [Fact]
    [Trait("Requirement", Requirement)]
    public void Another_default_of_an_old_column_still_touches_the_sheet()
        => Assert.Equal([SourceSheet], Plan(target: [new("A", Default: "3"), new("NEW", Default: "5")]).TouchedSheets);

    /// <summary>
    /// A column of a month, a calculated one and one a formula writes are not in the first delivery: they keep the rules they had, so
    /// their default value still refuses.
    /// </summary>
    [Theory]
    [InlineData("month")]
    [InlineData("calculated")]
    [InlineData("formulaOfColumn")]
    [InlineData("formulaOfRow")]
    [Trait("Requirement", Requirement)]
    public void Any_other_added_column_is_not_late(string kind)
    {
        var plan = Plan(
            target:
            [
                new("A"),
                new(
                    "NEW", kind == "calculated" ? CellDataType.Calculated : CellDataType.Decimal, "5",
                    Month: kind == "month" ? (byte)3 : null),
            ],
            formula: kind switch
            {
                "formulaOfColumn" => FormulaScope.Column,
                "formulaOfRow" => FormulaScope.Row,
                _ => null,
            });

        Assert.Empty(plan.LateColumns);
        Assert.Equal([SourceSheet], plan.TouchedSheets);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void A_renamed_column_is_not_late()
    {
        var plan = Plan(
            source: [new("OLD")], target: [new("NEW")],
            renames: [new VersionMigrationTableRename("T", "T", Columns: [new VersionMigrationColumnRename("OLD", "NEW")])]);

        Assert.Empty(plan.LateColumns);
        Assert.Equal([SourceSheet], plan.TouchedSheets);
    }

    /// <summary>
    /// The approved months are named in the preview, by the sheet of the column; a submitted month is not among them.
    /// </summary>
    [Fact]
    [Trait("Requirement", Requirement)]
    public void The_approved_months_are_named_and_refuse_nothing()
    {
        var plan = Plan(target: [new("A"), new("NEW", Default: "5")]);
        var changes = LockedMonthChanges.Find(
            [Locked(202601, DocumentStatus.Approved), Locked(202602, DocumentStatus.Approved), Locked(202603, DocumentStatus.Submitted)],
            plan, new SharedColumnGraph(Version(2, [new("A"), new("NEW")]), [], null), [], yearTarget: true, [], [], yearSource: true,
            [202601, 202602, 202603]);

        Assert.Empty(changes.Months);
        Assert.Empty(changes.Columns);
        var notice = Assert.Single(changes.Notices);
        Assert.Equal(
            (LockedMonthChanges.ColumnAfterApprovalKind, "S1.T.NEW", PermitMonthCoverage.DescribePeriods([202601, 202602])),
            (notice.Kind, notice.Path, notice.NewValue));
    }

    private static VersionMigrationLockedSheet Locked(int period, DocumentStatus status)
        => new(1, SourceSheet, period, status.ToString());

    private sealed record Column(
        string Code, CellDataType Type = CellDataType.Decimal, string? Default = null, bool Hidden = false, byte? Month = null);

    private static VersionMigrationPlan Plan(
        Column[] target, Column[]? source = null, Dictionary<string, string>? targetRowDefaults = null, FormulaScope? formula = null,
        IReadOnlyList<VersionMigrationTableRename>? renames = null)
        => VersionMigrationPlanner.Plan(
            Version(1, source ?? [new("A")]), Version(2, target, targetRowDefaults, formula), [], new Dictionary<int, long>(), renames);

    // The sheet is 110 or 210, its table ten times that, a column a hundred times that plus its number.
    private static int Id(int sheet, int column) => (sheet * 100) + column;

    private static TemplateVersionSnapshot Version(
        int version, Column[] columns, Dictionary<string, string>? rowDefaults = null, FormulaScope? formula = null)
    {
        var sheetId = (version * 100) + 10;
        var tableId = sheetId * 10;
        var sheet = new SheetDef(version, EcrCode.Create("S1"), Name("S1"), 1);
        SetId(sheet, sheetId);
        var table = new TableDef(tableId / 10, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, tableId);
        for (var i = 0; i < columns.Length; i++)
        {
            var spec = columns[i];
            var column = new ColumnDef(tableId, EcrCode.Create(spec.Code), Name(spec.Code), i + 1, spec.Type);
            SetId(column, Id(sheetId, i + 1));
            column.SetPresentation(spec.Default, displayFormat: null, styleId: null);
            column.SetHidden(spec.Hidden);
            if (spec.Month is { } month)
            {
                column.SetMonth(true, month);
            }

            table.AddColumn(column);
        }

        var row = new RowDef(tableId, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item);
        SetId(row, tableId + 1);
        row.SetCellDefaults(rowDefaults);
        table.AddRow(row);

        if (formula is { } scope)
        {
            var definition = new FormulaDef(tableId, scope, "1", ExpressionDialect.Template);
            if (scope == FormulaScope.Column)
            {
                definition.AssignColumn(Id(sheetId, columns.Length));
            }
            else
            {
                definition.AssignRow(row.Id);
            }

            table.AddFormula(definition);
        }

        sheet.AddTable(table);
        return new TemplateVersionSnapshot(
            version, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef>(), RowsByKey: new Dictionary<(int, string), RowDef>());
    }

    private static void SetId(object entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
