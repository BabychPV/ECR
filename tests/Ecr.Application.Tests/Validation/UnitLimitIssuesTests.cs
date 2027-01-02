using Ecr.Application.Documents.CellSources;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Validation;

/// <summary>F82: which cells are compared with the limits of a unit, and what the finding says.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait("Requirement", "F82")]
public sealed class UnitLimitIssuesTests
{
    private const int Percent = 11;
    private const int Density = 12;
    private const int Pressure = 13;
    private const int Loss = 14;
    private static readonly PeriodKey January = new(202601);

    /// <summary>Wrong rows of three tables: the first one leaves one finding of the limit, the others need more.</summary>
    private static readonly string[] CodesOfThreeTables = ["One", "Two", "Three"];

    private static readonly int[] RowsOfThreeTables = [UnitLimitIssues.MaxFindings - 1, 3, 4];

    private static readonly UnitCatalogSnapshot Catalogue = new(
        new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
        {
            ["share"] = new(Percent, "share", 1, SymbolL10n: Named("vol%", "% об.", "көл.%"), MinValue: 0m, MaxValue: 100m),
            ["dens"] = new(Density, "dens", 2, MinValue: 0m),
            ["press"] = new(Pressure, "press", 3),
            ["loss"] = new(Loss, "loss", 4, MaxValue: 0m),
        },
        new Dictionary<string, int>());

    private readonly TemplateBuilder _builder = new();
    private readonly ICellSourceCatalog _sources = Substitute.For<ICellSourceCatalog>();
    private readonly List<CellRecord> _cells = [];
    private readonly Dictionary<string, long> _rows = new(StringComparer.Ordinal);

    public UnitLimitIssuesTests()
        => _sources.ForVersionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(CellSourceBindingSet.None);

    /// <summary>The limits themselves are possible, everything beyond them is not; without a limit on a side that side is open.</summary>
    [Theory]
    [InlineData(Percent, "0", false)]
    [InlineData(Percent, "100", false)]
    [InlineData(Percent, "100.0000000000000001", true)]
    [InlineData(Percent, "-0.0000000000000001", true)]
    [InlineData(Density, "0", false)]
    [InlineData(Density, "13600", false)]
    [InlineData(Density, "-0.8", true)]
    [InlineData(Loss, "-5", false)]
    [InlineData(Loss, "0.1", true)]
    [InlineData(Pressure, "-1000", false)]
    public async Task Only_a_number_beyond_a_limit_is_found(int unitId, string number, bool found)
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        var column = _builder.Column(table, "Value", unitId: unitId);
        Cell(_builder.Row(table, "R1"), column, decimal.Parse(number, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(found ? 1 : 0, (await FindAsync(table)).Count);
    }

    /// <summary>Components in rows and months in columns: the unit stands on the row.</summary>
    [Fact]
    public async Task The_unit_of_the_row_counts_in_a_column_without_a_unit()
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        var plain = _builder.Column(table, "Jan", isMonthColumn: true);
        var density = WithUnit(_builder.Row(table, "DENSITY"), Density);
        var methane = WithUnit(_builder.Row(table, "METHANE"), Percent);
        var note = _builder.Row(table, "NOTE");
        Cell(density, plain, 870m);
        Cell(methane, plain, 870m);
        Cell(note, plain, 870m);

        var message = Assert.Single(await FindAsync(table));

        Assert.Equal(("METHANE", "Jan"), (message.RowKey, message.ColumnCode));
    }

    /// <summary>A column with a unit does not ask its rows, also when its own unit has no limits.</summary>
    [Theory]
    [InlineData(Density)]
    [InlineData(Pressure)]
    public async Task The_unit_of_the_column_goes_before_the_unit_of_the_row(int ofColumn)
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        var column = _builder.Column(table, "Value", unitId: ofColumn);
        Cell(WithUnit(_builder.Row(table, "R1"), Percent), column, 870m);

        Assert.Empty(await FindAsync(table));
    }

    /// <summary>A result is wrong because of the numbers it comes from: only the number a person can correct is named.</summary>
    [Fact]
    public async Task Calculated_and_empty_cells_deleted_columns_and_rows_of_another_month_are_left_out()
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        var column = _builder.Column(table, "Value", unitId: Percent);
        var deleted = _builder.Column(table, "Old", unitId: Percent);
        var formula = _builder.Column(table, "Sum", CellDataType.Formula, unitId: Percent);
        var (first, second, third) = (_builder.Row(table, "R1"), _builder.Row(table, "R2"), _builder.Row(table, "LATE"));
        TemplateBuilder.Delete(deleted);
        Cell(first, column, new CellValueData { ValueNumeric = 140m, IsCalculated = true });
        Cell(second, column, new CellValueData());
        Cell(first, deleted, 140m);
        Cell(first, formula, new CellValueData { ValueNumeric = 140m, IsCalculated = true });
        Cell(third, column, 140m);
        _rows.Remove("LATE");

        Assert.Empty(await FindAsync(table));
    }

    /// <summary>A formula that lets a person put a number in its place: that number is entered, the result of the formula is not.</summary>
    [Theory]
    [InlineData(FormulaScope.Column)]
    [InlineData(FormulaScope.Cell)]
    public async Task A_number_a_person_put_in_place_of_a_formula_is_checked(FormulaScope scope)
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        var column = _builder.Column(table, "Sum", CellDataType.Formula, unitId: Percent);
        var (first, second) = (_builder.Row(table, "R1"), _builder.Row(table, "R2"));
        _builder.Formula(table, "1", scope, column, scope == FormulaScope.Cell ? first : null).SetAllowManualOverride(true);
        Cell(first, column, 140m);
        Cell(second, column, new CellValueData { ValueNumeric = 140m, IsCalculated = true });

        Assert.Equal("R1", Assert.Single(await FindAsync(table)).RowKey);
    }

    /// <summary>The number of another month is found in its own month, once, not in all twelve.</summary>
    [Fact]
    public async Task A_column_of_another_month_is_left_out()
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        var (january, may) = (_builder.Column(table, "Jan", unitId: Percent), _builder.Column(table, "May", unitId: Percent));
        var row = _builder.Row(table, "R1");
        Cell(row, january, 140m);
        Cell(row, may, 150m);

        Assert.Equal("Jan", Assert.Single(await FindAsync(table, scope: new UnitLimitScope(Ids(may), Ids(), month: 1))).ColumnCode);
    }

    /// <summary>
    /// The first month keeps the numbers of a table with its months in rows: each row is found in its own month, one without a month in each and
    /// marked as shared by the year. A month the calendar does not have is nobody's, so its row is a shared one.
    /// </summary>
    [Theory]
    [InlineData(1, "JAN,ALWAYS,MARCH")]
    [InlineData(12, "DEC,BELOW,ALWAYS,MARCH")]
    public async Task A_row_is_checked_in_its_own_month(int month, string expected)
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas", layout: TableLayoutKind.PerPeriodInstance);
        var column = _builder.Column(table, "Value", unitId: Percent);
        foreach (var (key, own) in new[] { ("JAN", 1), ("DEC", 12), ("BELOW", 0), ("ALWAYS", 0), ("MARCH", 3) })
        {
            var row = _builder.Row(table, key);
            row.SetMonthNumber(own == 0 ? null : (byte)own);
            if (key == "BELOW")
            {
                row.SetParent(_builder.Build().RowsByKey[(table.Id, "DEC")].Id);
            }

            Cell(row, column, 140m);
        }

        var scope = new UnitLimitScope(Ids(), new HashSet<int> { 1, 12 }, month);

        var found = await FindAsync(table, scope: scope);
        Assert.Equal(expected.Split(','), found.Select(m => m.RowKey));
        Assert.Equal(["ALWAYS", "MARCH"], found.Where(m => UnitLimitIssues.SharedSheetOf(m) == table.SheetDefId).Select(m => m.RowKey));
        Assert.All(await FindAsync(table), m => Assert.Null(UnitLimitIssues.SharedSheetOf(m)));
    }

    /// <summary>A row a person added has no row in the template: only the column can say its unit.</summary>
    [Fact]
    public async Task An_added_row_is_checked_by_the_unit_of_the_column()
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas", TableRowMode.Dynamic);
        var column = _builder.Column(table, "Value", unitId: Percent);
        _rows["ADDED"] = 77;
        _cells.Add(new CellRecord(new CellAddress(January, 77, column.Id), table.Id, new CellValueData { ValueNumeric = 140m }));

        Assert.Equal("ADDED", Assert.Single(await FindAsync(table)).RowKey);
    }

    [Theory]
    [InlineData(true, ValidationSeverity.Error)]
    [InlineData(false, ValidationSeverity.Warning)]
    public async Task An_error_in_new_versions_a_warning_in_older_ones(bool enforces, ValidationSeverity severity)
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        Cell(_builder.Row(table, "R1"), _builder.Column(table, "Value", unitId: Percent), 140m);

        var message = Assert.Single(await FindAsync(table, enforces));

        Assert.Equal(severity, message.Severity);
        Assert.Equal(UnitLimitIssues.RuleCode, message.RuleCode);
        Assert.False(message.BlocksSave);
    }

    /// <summary>What is wrong, what is possible and what to do, in the language of the reader.</summary>
    [Theory]
    [InlineData("en", "R1, Value: 140 vol% is not possible, allowed is 0 – 100. Correct the value, or the unit in the template if it is wrong.")]
    [InlineData("ru", "R1, Value: значение 140 % об. невозможно, допустимо 0 – 100. Исправьте значение или единицу в шаблоне, если она неверна.")]
    [InlineData("kz", "R1, Value: 140 көл.% мәні мүмкін емес, рұқсат етілгені: 0 – 100. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз.")]
    public async Task The_text_names_the_number_the_unit_and_what_is_possible(string language, string expected)
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        Cell(_builder.Row(table, "R1"), _builder.Column(table, "Value", unitId: Percent), 140m);

        Assert.Equal(expected, Assert.Single(await FindAsync(table, language: language)).Message);
    }

    /// <summary>
    /// A unit is shown as the page of units shows it: a symbol an administrator gave stays; without one, or where it repeats the code, the code is
    /// written for a person. Mutation: put the symbol as it is - the two rows with a repeated code are red.
    /// </summary>
    [Theory]
    [InlineData("pct_vol", null, "% vol")]
    [InlineData("pct_vol", "pct_vol", "% vol")]
    [InlineData("kg_per_Sm3", "kg_per_Sm3", "kg/Sm³")]
    [InlineData("pct_vol", "vol.-%", "vol.-%")]
    public async Task The_text_never_shows_the_code_of_a_unit(string code, string? symbol, string expected)
    {
        var unit = new UnitRef(Percent, code, 1, SymbolL10n: symbol is null ? null : Named(symbol, symbol, symbol), MinValue: 0m, MaxValue: 100m);
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase) { [code] = unit }, new Dictionary<string, int>()));
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        Cell(_builder.Row(table, "R1"), _builder.Column(table, "Value", unitId: Percent), 140m);
        var limits = await UnitLimitIssues.ForAsync(units, _sources, [table], CancellationToken.None);

        var message = Assert.Single(await limits.FindAsync(
            _builder.Build(), table, _cells, _rows, UnitLimitScope.Everything, "ru", CancellationToken.None));

        Assert.Contains($" 140 {expected} ", message.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A cell the template closes, or one a source fills in and lets nobody change: the text names who can correct it. Where a person may put
    /// a number in place of the one of the source, the usual text stands.
    /// </summary>
    [Theory]
    [InlineData("column", Percent, "validation.unit.lockedOutside")]
    [InlineData("row", Density, "validation.unit.lockedBelow")]
    [InlineData("source", Loss, "validation.unit.lockedAbove")]
    [InlineData("source with a number by hand", Loss, "validation.unit.above")]
    [InlineData("open", Density, "validation.unit.below")]
    public async Task A_cell_nobody_can_edit_has_its_own_text(string kind, int unitId, string key)
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        var column = _builder.Column(table, "Value", unitId: unitId);
        var row = _builder.Row(table, "R1");
        row.SetReadOnly(kind == "row");
        column.SetReadOnly(kind == "column");
        CellSourceBindingFact Bound(string rowKey, bool byHand)
            => new(1, table.Id, column.Id, rowKey, AggregationKind.Sum, false, CellWindowSpec.CalendarMonth, byHand);
        _sources.ForVersionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(
            kind.StartsWith("source", StringComparison.Ordinal)
                ? new CellSourceBindingSet([Bound("R1", kind != "source"), Bound("R2", byHand: false)])
                : CellSourceBindingSet.None);
        Cell(row, column, unitId == Density ? -1m : 140m);

        Assert.Equal(key, Assert.Single(await FindAsync(table)).MessageKey);
    }

    /// <summary>The findings stand in the order of the table, not of the storage.</summary>
    [Fact]
    public async Task Findings_follow_the_rows_and_the_columns_of_the_table()
    {
        var table = _builder.Table(_builder.Sheet("Lab"), "Gas");
        var (a, b) = (_builder.Column(table, "Alpha", unitId: Percent), _builder.Column(table, "Beta", unitId: Percent));
        var (second, first) = (_builder.Row(table, "R2", ordinal: 2), _builder.Row(table, "R1", ordinal: 1));
        foreach (var (row, column) in new[] { (second, b), (second, a), (first, b), (first, a) })
        {
            Cell(row, column, 140m);
        }

        Assert.Equal(["R1.Alpha", "R1.Beta", "R2.Alpha", "R2.Beta"], (await FindAsync(table)).Select(m => $"{m.RowKey}.{m.ColumnCode}"));
    }

    /// <summary>
    /// The limit is one for all tables of the check: the second table gets what is left of it, the third one nothing, and one line at the
    /// first table that was cut has the number of all that are not named.
    /// </summary>
    [Fact]
    public async Task Only_so_many_are_named_and_the_rest_is_counted()
    {
        var sheet = _builder.Sheet("Lab");
        var tables = CodesOfThreeTables.Select(code => _builder.Table(sheet, code)).ToList();
        foreach (var (table, rows) in tables.Zip(RowsOfThreeTables))
        {
            var column = _builder.Column(table, "Value", unitId: Percent);
            for (var i = 1; i <= rows; i++)
            {
                Cell(_builder.Row(table, $"{table.Code}_{i}"), column, 140m);
            }
        }

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(Catalogue);
        var limits = await UnitLimitIssues.ForAsync(units, _sources, tables, CancellationToken.None);
        var snapshot = _builder.Build() with { EnforcesUnitLimits = true };
        var named = new List<int>();
        foreach (var table in tables)
        {
            Assert.Equal(named.Count > 1, limits.More(snapshot, "en") is not null);
            named.Add((await limits.FindAsync(
                snapshot, table, [.. _cells.Where(c => c.TableDefId == table.Id)], _rows, UnitLimitScope.Everything, "en",
                CancellationToken.None)).Count);
        }

        Assert.Equal([UnitLimitIssues.MaxFindings - 1, 1, 0], named);
        Assert.Equal(6, limits.Unlisted);
        var more = limits.More(snapshot, "en")!;
        Assert.Equal((tables[1].Id, ValidationSeverity.Error, "6"), (more.TableDefId, more.Severity, more.Params!["count"]));
        Assert.StartsWith("6 more numbers outside the limits", more.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// F427: the line counts the numbers of all columns, so a reader who does not see one of them gets no such line, wherever the column is.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_rest_is_counted_only_for_who_sees_every_column(bool closed)
    {
        var sheet = _builder.Sheet("Lab");
        var table = _builder.Table(sheet, "First");
        _builder.Column(table, "Value", unitId: Percent);
        var other = _builder.Column(_builder.Table(sheet, "Second"), "Value", unitId: Percent);
        var rights = new AccessBuilder { UserId = 9 }.Permission("Document.View")
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        var scope = DocumentReadScope.For(
            (closed ? rights.Deny(ResourceKind.Column, other.Id) : rights).Build(), AccessBuilder.ProjectId, _builder.Build());
        var more = new ValidationMessage(
            ValidationSeverity.Error, "RULE", "6 more", table.Id, RowKey: null, ColumnCode: null, BlocksSave: false,
            MessageKey: ValidationMessageTemplates.UnitMore);

        Assert.Equal(!closed, HiddenValidationIssues.CanSee(scope, more));
        Assert.True(HiddenValidationIssues.CanSee(scope, more with { MessageKey = null }));
    }

    /// <summary>A template without units costs nothing: the catalogue is not read.</summary>
    [Fact]
    public async Task The_catalogue_is_read_only_when_a_table_has_a_unit_and_once_for_all_tables()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(Catalogue);
        var sheet = _builder.Sheet("Lab");
        var plain = _builder.Table(sheet, "Plain");
        _builder.Column(plain, "Value");
        TemplateBuilder.Delete(_builder.Column(plain, "Old", unitId: Percent));

        var none = await UnitLimitIssues.ForAsync(units, sources: null, [plain], CancellationToken.None);

        Assert.False(none.Applies(plain));
        await units.DidNotReceive().GetAsync(Arg.Any<CancellationToken>());

        var tables = Enumerable.Range(1, 90).Select(i => _builder.Table(sheet, $"T{i}")).ToList();
        tables.ForEach(t => _builder.Column(t, "Value", unitId: Percent));
        var some = await UnitLimitIssues.ForAsync(units, sources: null, [plain, .. tables], CancellationToken.None);

        Assert.All(tables, t => Assert.True(some.Applies(t)));
        Assert.False(some.Applies(plain));
        await units.Received(1).GetAsync(Arg.Any<CancellationToken>());
    }

    private async Task<IReadOnlyList<ValidationMessage>> FindAsync(
        TableDef table, bool enforces = true, UnitLimitScope? scope = null, string language = "en")
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(Catalogue);
        var limits = await UnitLimitIssues.ForAsync(units, _sources, [table], CancellationToken.None).ConfigureAwait(false);
        return await limits.FindAsync(
                _builder.Build() with { EnforcesUnitLimits = enforces }, table, _cells, _rows, scope ?? UnitLimitScope.Everything, language,
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static HashSet<int> Ids(params ColumnDef[] columns) => [.. columns.Select(c => c.Id)];

    private void Cell(RowDef row, ColumnDef column, decimal number) => Cell(row, column, new CellValueData { ValueNumeric = number });

    private void Cell(RowDef row, ColumnDef column, CellValueData value)
    {
        _rows[row.RowKeyValue] = row.Id;
        _cells.Add(new CellRecord(new CellAddress(January, row.Id, column.Id), column.TableDefId, value));
    }

    private static RowDef WithUnit(RowDef row, int unitId)
    {
        row.SetUnit(unitId);
        return row;
    }

    private static Dictionary<string, string> Named(string en, string ru, string kz) => new() { ["en"] = en, ["ru"] = ru, ["kz"] = kz };
}
