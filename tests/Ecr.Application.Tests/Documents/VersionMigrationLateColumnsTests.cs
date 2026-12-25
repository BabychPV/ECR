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
    /// The result of a methodology and what a formula writes are late like a typed value: the approved months show the column empty.
    /// </summary>
    [Theory]
    [InlineData("calculated")]
    [InlineData("formulaOfColumn")]
    [InlineData("formulaOfRow")]
    [Trait("Requirement", Requirement)]
    public void A_calculated_column_is_late_and_touches_nothing(string kind)
    {
        var plan = Plan(
            target: [new("A"), new("NEW", kind == "calculated" ? CellDataType.Calculated : CellDataType.Decimal, "5")],
            formula: kind switch
            {
                "formulaOfColumn" => FormulaScope.Column,
                "formulaOfRow" => FormulaScope.Row,
                _ => null,
            });

        Assert.Equal("S1.T.NEW", Assert.Single(plan.LateColumns).Path);
        Assert.Empty(plan.TouchedSheets);
    }

    /// <summary>A column of a month belongs to that month: it keeps the rules it had, so its default value still refuses.</summary>
    [Fact]
    [Trait("Requirement", Requirement)]
    public void A_column_of_a_month_is_not_late()
    {
        var plan = Plan(target: [new("A"), new("NEW", Default: "5", Month: 3)]);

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

    /// <summary>
    /// The new column is calculated in the open months. The approved month doesn't have it, so its number changes nothing there; the months
    /// are named like those of a typed column.
    /// </summary>
    /// <param name="bound">The number comes from a methodology that has a result already; otherwise from a formula.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", Requirement)]
    public void A_calculated_column_changes_no_approved_month(bool bound)
    {
        var type = bound ? CellDataType.Calculated : CellDataType.Formula;
        var plan = Plan(target: [new("A"), new("NEW", type)], formula: bound ? null : FormulaScope.Column);
        var added = Id(TargetSheet, 2);
        plan = plan with { SharedFormulaColumnIds = plan.SharedFormulaColumnIds.Append(added).ToHashSet() };

        var changes = Find(
            plan, Version(2, [new("A"), new("NEW", type)]),
            bound ? [new VersionMigrationHiddenValue(1, null, added, 202601)] : [], holdsBindings: true);

        Assert.Empty(changes.Months);
        Assert.Empty(changes.Columns);
        Assert.Equal(LockedMonthChanges.ColumnAfterApprovalKind, Assert.Single(changes.Notices).Kind);
    }

    /// <summary>An approval from before the update holds no bindings and reads the present ones: it would show the number at once.</summary>
    [Fact]
    [Trait("Requirement", Requirement)]
    public void An_approval_without_its_own_bindings_still_refuses_a_ready_result()
    {
        var plan = Plan(target: [new("A"), new("NEW", CellDataType.Calculated)]);

        var changes = Find(
            plan, Version(2, [new("A"), new("NEW", CellDataType.Calculated)]),
            [new VersionMigrationHiddenValue(1, null, Id(TargetSheet, 2), 202601)], holdsBindings: false);

        Assert.Equal("S1.T.NEW", Assert.Single(changes.Columns).Path);
    }

    /// <summary>A formula of a column both versions have now reads the new column: the approved month shows its number, so it refuses.</summary>
    [Fact]
    [Trait("Requirement", Requirement)]
    public void An_old_column_calculated_from_the_new_one_still_refuses()
    {
        var plan = Plan(target: [new("A"), new("NEW")], formula: FormulaScope.Column);
        plan = plan with { SharedFormulaColumnIds = new HashSet<int> { Id(TargetSheet, 1), Id(TargetSheet, 2) } };

        var changes = Find(plan, Version(2, [new("A"), new("NEW")]), [], holdsBindings: true);

        Assert.Equal("S1.T.A", Assert.Single(changes.Columns).Path);
    }

    /// <summary>
    /// The same with January approved and February open: the recalculation of a table kept once for the year writes while any month is open, so
    /// January shows the new number too. With both approved nothing is written.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", Requirement)]
    public void An_old_column_calculated_from_the_new_one_refuses_for_an_approved_first_month(bool anotherOpen)
    {
        var plan = Plan(target: [new("NEW"), new("A")], formula: FormulaScope.Column);
        plan = plan with { SharedFormulaColumnIds = new HashSet<int> { Id(TargetSheet, 2) } };
        List<VersionMigrationLockedSheet> states = [Locked(202601, DocumentStatus.Approved)];
        if (!anotherOpen)
        {
            states.Add(Locked(202602, DocumentStatus.Approved));
        }

        var changes = LockedMonthChanges.Find(
            states, plan, new SharedColumnGraph(Version(2, [new("NEW"), new("A")], formula: FormulaScope.Column), [], null), [], yearTarget: true, [], [],
            yearSource: true, [202601, 202602]);

        Assert.Equal(anotherOpen ? [202601] : [], changes.Months.Select(m => m.PeriodKey).ToArray());
    }

    /// <summary>February is approved, the first month of the year is open.</summary>
    private static LockedMonthChanges Find(
        VersionMigrationPlan plan, TemplateVersionSnapshot target, IReadOnlyList<VersionMigrationHiddenValue> hidden, bool holdsBindings)
        => LockedMonthChanges.Find(
            [Locked(202602, DocumentStatus.Approved) with { HoldsBindings = holdsBindings }], plan,
            new SharedColumnGraph(target, [], null), [], yearTarget: true, [], hidden, yearSource: true, [202601, 202602]);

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
