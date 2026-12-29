// tests/Ecr.Application.Tests/Validation/ChecksOfTheMonthTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Tests.Recalculation;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Validation;

/// <summary>
/// F334: a year document shows the whole year in every month. An empty required cell or a broken rule of December must not stop January, and
/// must stop December; what has no month stops every month.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait("Requirement", "F334")]
public sealed class ChecksOfTheMonthTests
{
    private static readonly PeriodKey Period = new(202601);
    private static readonly IReadOnlyDictionary<string, ExpressionValue> NoHeaders = new Dictionary<string, ExpressionValue>();

    /// <summary>
    /// Every rule is broken (all numbers are 1). MUTATION: pass every rule on - the lines of the other month are red; leave a rule as soon as it
    /// reads another month - "M1M2" is red; leave a rule whose reads are not known - "OTHER" and "WHERE" are red.
    /// </summary>
    /// <param name="month">The checked month: columns M1 and M2 are of January and February, M3 has no period in the calendar.</param>
    /// <param name="scope">Level of the rules: a row or the table.</param>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task A_rule_is_checked_by_the_month_it_is_about(int month, byte scope)
    {
        var builder = new TemplateBuilder();
        var sheet = builder.Sheet("S");
        var table = builder.Table(sheet, "T", TableRowMode.Mixed);
        ColumnDef[] months = [.. Enumerable.Range(1, 3).Select(m => builder.Column(table, $"M{m}", isMonthColumn: true))];
        var common = builder.Column(table, "COMMON");
        builder.Row(table, "R1");
        builder.Column(builder.Table(sheet, "OTHER"), "X");
        Add(table, "M1", scope, "[M1] > 5");
        Add(table, "M2", scope, "[M2] > 5");
        Add(table, "M2COMMON", scope, "[M2] > [COMMON]");
        Add(table, "M1M2", scope, "[M1] > [M2]");
        Add(table, "NAMED2", scope, "[R1].[M2] > 5");
        Add(table, "COMMON", scope, "[COMMON] > 5");
        Add(table, "NOPERIOD", scope, "[M3] > 5");
        Add(table, "SETON2", scope, "[COMMON] > 7", months[1].Id);
        Add(table, "SETON1", scope, "[M2] > 7", months[0].Id);
        var other = Add(table, "OTHER", scope, "[M2] + [OTHER].[R9].[X] > 9");
        var where = Add(table, "WHERE", scope, "SUM([T].[WHERE [COMMON] = 1].[M2]) > 99");
        var checkedOnly = new UnitLimitScope(new HashSet<int> { months[month == 1 ? 1 : 0].Id }, new HashSet<int>(), month);

        var found = await FindAsync(builder.Build(), table, [.. months, common], ["R1"], checkedOnly);

        // Rows of this table are added by people, so a row named by its key is not resolved: NAMED2 is not left to February.
        string[] ofBoth = ["M1M2", "COMMON", "NOPERIOD", "NAMED2"];
        string[] ofOne = month == 1 ? ["M1", "SETON1"] : ["M2", "M2COMMON", "SETON2"];
        Assert.Equal(
            ofBoth.Concat(ofOne).Order(StringComparer.Ordinal),
            found.Select(m => m.RuleCode).Where(c => c is not ("OTHER" or "WHERE") && c != ValidationEngine.BrokenRuleCode)
                .Order(StringComparer.Ordinal));

        // What cannot be read in full is answered by every month, as before: a finding of its own or that of a broken rule.
        var everywhere = await FindAsync(builder.Build(), table, [.. months, common], ["R1"], UnitLimitScope.Everything);
        Assert.Equal(About(everywhere, other, where), About(found, other, where));
        Assert.NotEqual(0, About(found, other, where));
    }

    /// <summary>
    /// The months in rows: a rule of a row belongs to the month of the row, one of the table to the month of the rows it names; a row without a
    /// month is of every month. MUTATION: use the rules of the first row for all rows - red.
    /// </summary>
    [Theory]
    [InlineData(1, "JAN:EACH|ALWAYS:EACH|:TABLE")]
    [InlineData(12, "DEC:EACH|ALWAYS:EACH|:TABLE|:NAMED")]
    public async Task A_rule_of_a_row_belongs_to_the_month_of_the_row(int month, string expected)
    {
        var builder = new TemplateBuilder();
        var table = builder.Table(builder.Sheet("S"), "T", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        var value = builder.Column(table, "V");
        builder.Row(table, "ALWAYS");
        builder.Row(table, "DEC").SetMonthNumber(12);
        builder.Row(table, "JAN").SetMonthNumber(1);
        Add(table, "EACH", 1, "[V] > 5");
        Add(table, "NAMED", 2, "[DEC].[V] > 5");
        Add(table, "TABLE", 2, "[V] > 5");
        var scope = new UnitLimitScope(new HashSet<int>(), new HashSet<int> { 1, 12 }, month);

        var found = await FindAsync(builder.Build(), table, [value], ["ALWAYS", "DEC", "JAN"], scope);

        Assert.Equal(
            expected.Split('|').Order(StringComparer.Ordinal), found.Select(m => $"{m.RowKey}:{m.RuleCode}").Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// MUTATION: do not ask <c>asked</c> - January names the cells of December; ask for the columns with the month only - "COMMON" is red.
    /// </summary>
    [Theory]
    [InlineData(1, "COMMON|M1")]
    [InlineData(2, "COMMON|M2")]
    public void An_empty_required_cell_is_named_in_its_own_month_and_a_common_one_in_every_month(int month, string expected)
    {
        var builder = new TemplateBuilder();
        var table = builder.Table(builder.Sheet("S"), "T");
        List<ColumnDef> columns =
        [
            builder.Column(table, "M1", isMonthColumn: true), builder.Column(table, "M2", isMonthColumn: true), builder.Column(table, "COMMON"),
        ];
        var scope = new UnitLimitScope(new HashSet<int> { columns[2 - month].Id }, new HashSet<int>(), month);
        var snapshot = builder.Build();
        var rows = new Dictionary<string, long>(StringComparer.Ordinal) { ["R1"] = 1 };

        var found = TableValidation.MissingRequiredColumnMessages(
            table, columns, [], rows, "en", (column, rowKey) => scope.Includes(snapshot, column, rowKey));

        Assert.Equal(expected.Split('|'), found.Select(m => m.ColumnCode!).Order(StringComparer.Ordinal));
        Assert.Equal(3, TableValidation.MissingRequiredColumnMessages(table, columns, [], rows).Count);
    }

    /// <summary>
    /// What is said about the table or a row as a whole, or about a column that is not of the table, is of every month. MUTATION: answer
    /// <c>false</c> for any of them - red.
    /// </summary>
    [Theory]
    [InlineData("M1", "R1", true)]
    [InlineData("M2", "R1", false)]
    [InlineData("COMMON", "R1", true)]
    [InlineData("M2", null, true)]
    [InlineData(null, "R1", true)]
    [InlineData("ELSEWHERE", "R1", true)]
    public void A_finding_belongs_to_the_month_of_the_cell_it_names(string? column, string? row, bool ofJanuary)
    {
        var builder = new TemplateBuilder();
        var table = builder.Table(builder.Sheet("S"), "T");
        builder.Column(table, "M1", isMonthColumn: true);
        var february = builder.Column(table, "M2", isMonthColumn: true);
        builder.Column(table, "COMMON");
        var snapshot = builder.Build();
        var finding = new ValidationMessage(ValidationSeverity.Error, "X", "x", table.Id, row, column, BlocksSave: false);

        Assert.Equal(ofJanuary, new UnitLimitScope(new HashSet<int> { february.Id }, new HashSet<int>(), 1).Answers(snapshot, table)(finding));
        Assert.True(UnitLimitScope.Everything.Answers(snapshot, table)(finding));
    }

    private static int About(IReadOnlyList<ValidationMessage> found, params ValidationRule[] rules)
        => found.Count(m => rules.Any(r => m.RuleCode == r.Code || m.Params?.GetValueOrDefault("rule") == r.Code));

    private static async Task<IReadOnlyList<ValidationMessage>> FindAsync(
        TemplateVersionSnapshot snapshot, TableDef table, ColumnDef[] columns, string[] rows, UnitLimitScope scope)
    {
        var rowIds = rows.Select((key, i) => (key, Id: (long)(i + 1))).ToDictionary(r => r.key, r => r.Id, StringComparer.Ordinal);
        List<CellRecord> cells =
        [
            .. rowIds.Values.SelectMany(row => columns.Select(c =>
                new CellRecord(new CellAddress(Period, row, c.Id), table.Id, new CellValueData { ValueNumeric = 1m }))),
        ];
        return await TableValidation.RunAsync(
            new ValidationEngine(new CountingFormulaEngine()), Substitute.For<IRegistryStore>(), snapshot, table, cells, rowIds, NoHeaders, "en",
            default, scope);
    }

    private static ValidationRule Add(TableDef table, string code, byte scope, string expression, int? columnDefId = null)
    {
        var rule = new ValidationRule(
            table.Id, EcrCode.Create(code), ValidationSeverity.Error, scope, expression,
            new LocalizedText(new Dictionary<string, string> { ["en"] = code }), columnDefId);
        table.AddValidationRule(rule);
        return rule;
    }
}
