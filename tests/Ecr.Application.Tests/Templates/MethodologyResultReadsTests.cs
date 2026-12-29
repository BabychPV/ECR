using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Application.Templates.Package;
using Ecr.Application.Templates.Package.Import;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// F332: a template formula and a relation that sums take stored cells, and a methodology's result is not stored in one, so the sum was 0
/// without a word. Such a read is refused with the name of the column.
/// </summary>
/// <remarks>
/// Mutations: no call in <see cref="PublishChecks.CheckExpression"/> - all refusals are red; do not go into the condition of a row choice -
/// "a condition" is red; no ranges - "a range" is red; <see cref="ExpressionScope.IsRule"/> not looked at - the rule is red.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait("Finding", "F332")]
public sealed class MethodologyResultReadsTests
{
    private static readonly RealFormulaEngine Engine = new();

    [Theory]
    [InlineData("[RES] * 2", "RES")]
    [InlineData("SUM([R1:R3].[RES])", "RES")]
    [InlineData("IF([Jan] > 0, 1, ROUND([R1].[RES], 2))", "RES")]
    [InlineData("[Period:-1].[RES]", "RES")]
    [InlineData("SUM([Other].[O1].[TOTAL])", "TOTAL")]
    [InlineData("SUM([Free].[WHERE [OK] > 0].[TOTAL])", "TOTAL")]
    [InlineData("SUM([Free].[WHERE [TOTAL] > 0].[OK])", "TOTAL")]
    public void A_formula_that_reads_a_result_column_is_refused(string expression, string column)
    {
        var found = Assert.Single(Run(expression));

        Assert.Equal(MethodologyResultReads.ColumnKey, found.MessageKey);
        Assert.Equal(column, found.MessageParams!["column"]);
        Assert.Contains($"\"{column}\"", found.Message, StringComparison.Ordinal);
    }

    /// <summary>Month cells of a calculated row; the last case is a formula of a column, which works in every row.</summary>
    [Theory]
    [InlineData("[F_Total].[Jan]", "R1")]
    [InlineData("SUM([R1:F_Total].[Jan])", "R1")]
    [InlineData("[Jan] + 1", "F_Total")]
    [InlineData("[Jan] + 1", null)]
    public void A_formula_that_reads_months_of_a_calculated_row_is_refused(string expression, string? ownRow)
    {
        var found = Assert.Single(Run(expression, ownRow, calculatedRow: true));

        Assert.Equal(MethodologyResultReads.RowKey, found.MessageKey);
        Assert.Equal(("F_Total", "Jan"), (found.MessageParams!["row"], found.MessageParams["column"]));
    }

    [Theory]
    [InlineData("SUM([R1:R3].[Jan]) + [NOTE]", null, false)]
    [InlineData("SUM([R1:R3].[Jan])", "R1", true)]
    [InlineData("[Jan] + 1", "R1", true)]
    [InlineData("[F_Total].[NOTE]", "R1", true)]
    [InlineData("SUM([Free].[WHERE [OK] > 0].[OK])", null, false)]
    public void Entered_cells_are_read_as_before(string expression, string? ownRow, bool calculatedRow)
        => Assert.Empty(Run(expression, ownRow, calculatedRow));

    /// <summary>
    /// A formula of the column gives no number to a row that has a formula of its own in that column, and so reads nothing there. One in another column
    /// doesn't help: the total would still be made of months that are not stored.
    /// </summary>
    [Theory]
    [InlineData("OUT", false)]
    [InlineData("NOTE", true)]
    public void A_calculated_row_with_its_own_formula_is_not_read_by_the_formula_of_the_column(string columnOfRow, bool refused)
    {
        var (version, main) = Version(calculatedRow: true);
        var ofColumn = new FormulaDef(main.Id, FormulaScope.Column, "[Jan] + 1", ExpressionDialect.Template);
        ofColumn.AssignColumn(main.Columns.Single(c => c.Code == "OUT").Id);
        main.AddFormula(ofColumn);
        var ofRow = new FormulaDef(main.Id, FormulaScope.Cell, "1", ExpressionDialect.Template);
        ofRow.AssignCell(main.Rows.Single(r => r.RowKeyValue == "F_Total").Id, main.Columns.Single(c => c.Code == columnOfRow).Id);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(ofRow, 900);
        main.AddFormula(ofRow);

        Assert.Equal(refused, PublishChecks.Run(version, Engine).Any(d => d.MessageKey == MethodologyResultReads.RowKey));
    }

    /// <summary>
    /// Results that are out of date are said once, by the sheet: what a rule or a comparison says about such a number is left out, the rest stays.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Findings_about_old_results_are_left_out(bool old)
    {
        var (version, main) = Version(calculatedRow: false);
        foreach (var (code, expression) in new[] { ("ONRES", "[RES] > 0"), ("ONJAN", "[Jan] > 0") })
        {
            main.AddValidationRule(new ValidationRule(
                main.Id, EcrCode.Create(code), ValidationSeverity.Error, scope: 1, expression,
                new LocalizedText(new Dictionary<string, string> { ["en"] = code })));
        }

        var other = version.Sheets.Single().Tables.Single(t => t.Code == "Other");
        Ecr.Application.Validation.ValidationMessage Of(string rule, string? column = null, int? source = null, string? sourceColumn = null, string? broken = null)
            => new(
                ValidationSeverity.Error, rule, rule, main.Id, "R1", column, BlocksSave: false, source, sourceColumn,
                Params: broken is null ? null : new Dictionary<string, string> { ["rule"] = broken });
        var ofResults = new[]
        {
            Of("ONRES"), Of(Ecr.Application.Validation.ValidationEngine.BrokenRuleCode, broken: "ONRES"), Of("REL-1", "RES", other.Id, "Jan"),
            Of("REL-2", "Jan", other.Id, "TOTAL"),
        };
        var others = new[]
        {
            Of("ONJAN"), Of(Ecr.Application.Validation.ValidationEngine.BrokenRuleCode, broken: "ONJAN"), Of("REL-3", "Jan", main.Id, "NOTE"),
        };
        var freshness = Of("ECR-SUB-4221") with { MessageKey = Ecr.Application.Workflow.SubmitBlockChecks.StaleMethodologyMessageKey };
        List<Ecr.Application.Validation.ValidationMessage> messages = [.. ofResults, .. others, .. old ? [freshness] : Array.Empty<Ecr.Application.Validation.ValidationMessage>()];

        Ecr.Application.Validation.ResultsInRules.LeaveOldNumbers(
            messages, PublishChecks.Snapshot(version), new Ecr.Application.Validation.ValidationEngine(Engine));

        Assert.Equal<Ecr.Application.Validation.ValidationMessage>(old ? others.Append(freshness) : ofResults.Concat(others), messages);
    }

    [Fact]
    public void A_rule_may_read_results()
    {
        var (version, main) = Version(calculatedRow: true);
        foreach (var (code, expression) in new[] { ("A", "[RES] > 0"), ("B", "[Jan] >= 0") })
        {
            main.AddValidationRule(new ValidationRule(
                main.Id, EcrCode.Create(code), ValidationSeverity.Warning, scope: 1, expression,
                new LocalizedText(new Dictionary<string, string> { ["en"] = code })));
        }

        Assert.Empty(RuleExpressionChecks.Check(version, Engine));
    }

    /// <summary>F335: results are asked for only where a rule names one, and then once for all tables; otherwise nothing is asked.</summary>
    [Theory]
    [InlineData("[RES] > 0", true, true)]
    [InlineData("SUM([R1:R3].[RES]) >= [Jan]", true, true)]
    [InlineData("[F_Total].[Jan] > 0", true, true)]
    [InlineData("[NOTE] > 0", true, false)]
    [InlineData("[RES] >", true, false)]
    [InlineData("[RES] > 0", false, false)]
    [InlineData("[R1].[RES] > 0", true, true, TableRowMode.Mixed)]
    public async Task Results_are_read_for_the_rules_that_name_one(
        string expression, bool active, bool read, TableRowMode mode = TableRowMode.Fixed)
    {
        var (version, main) = Version(calculatedRow: true, mode);
        var rule = new ValidationRule(
            main.Id, EcrCode.Create("R"), ValidationSeverity.Warning, scope: 1, expression,
            new LocalizedText(new Dictionary<string, string> { ["en"] = "R" }));
        main.AddValidationRule(rule);
        rule.Update(rule.Severity, rule.Scope, rule.Expression, rule.MessageL10n, rule.ColumnDefId, active);
        var snapshot = new TemplateVersionSnapshot(
            version.Id, 0, [.. version.Sheets], version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).ToDictionary(c => c.Id),
            version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Rows).ToDictionary(r => (r.TableDefId, r.RowKeyValue)));
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        var shown = new ShownResults(methodologies, Substitute.For<ICalculationResultStore>(), router: null);
        var instances = Enumerable.Range(1, 2).Select(id => (new TableInstanceRef(id, 7, main.Id, version.Id, 202601), main, snapshot)).ToList();

        var cells = await Ecr.Application.Validation.ResultsInRules.ReadAsync(
            shown, new Ecr.Application.Validation.ValidationEngine(Engine), documentId: 7, new PeriodKey(202601), instances,
            new Dictionary<long, IReadOnlyDictionary<string, long>>(), new Dictionary<long, IReadOnlyList<CellRecord>>(), CancellationToken.None);

        Assert.Equal(read ? [1L, 2L] : [], cells.Keys.Order());
        Assert.Equal(read, methodologies.ReceivedCalls().Any());
    }

    [Theory]
    [InlineData(TableRelationKind.Rollup, "RES", "NOTE", "RES")]
    [InlineData(TableRelationKind.Rollup, "Jan", "RES", "RES")]
    [InlineData(TableRelationKind.Rollup, "Jan", "NOTE", null)]
    [InlineData(TableRelationKind.Mirror, "RES", "NOTE", null)]
    public void A_relation_that_sums_over_a_result_is_refused(TableRelationKind kind, string sum, string key, string? refused)
    {
        var (_, main) = Version(calculatedRow: false);

        var found = MethodologyResultReads.OfRelation(
            "REL", kind, $$"""{"keys":[{"source":"{{key}}","target":"NOTE"}]}""",
            $$"""{"sourceColumn":"{{sum}}","targetColumn":"OUT","aggregate":"sum"}""", main, main);

        Assert.Equal(refused, found?.MessageParams?["column"]);
        Assert.Equal(refused is null ? null : MethodologyResultReads.RelationKey, found?.MessageKey);
    }

    /// <summary>An import answers with what saving would.</summary>
    [Fact]
    public void An_import_is_blocked_by_the_same_reads()
    {
        var package = TemplateImportPlannerTests.Package();
        var sheet = package.TemplateVersion.Sheets[0];
        var table = sheet.Tables[0];
        var result = table.Columns[0] with { Code = "RESX", Ordinal = 90, DataType = CellDataType.Calculated, IsMonthColumn = false, MonthNumber = null };
        var target = result with { Code = "OUTX", Ordinal = 91, DataType = CellDataType.Formula };

        IReadOnlyList<TemplateImportIssueDto> Blockers(string expression)
        {
            var changed = table with
            {
                Columns = [.. table.Columns, result, target],
                Formulas = [.. table.Formulas, new TemplatePackageFormulaDto(FormulaScope.Column, "OUTX", null, ExpressionDialect.Template, expression, false, false, false)],
            };
            var asked = package with
            {
                TemplateVersion = package.TemplateVersion with
                {
                    Sheets = [sheet with { Tables = [changed, .. sheet.Tables.Skip(1)] }, .. package.TemplateVersion.Sheets.Skip(1)],
                },
            };
            return TemplateImportPlanner.Plan(asked, TemplateImportPlannerTests.SameState(asked), accept: null, Engine).Blockers;
        }

        Assert.DoesNotContain(Blockers("1 + 1"), b => b.Detail.Contains("RESX", StringComparison.Ordinal));
        var blocker = Assert.Single(Blockers("[RESX] + 1"), b => b.Detail.Contains("RESX", StringComparison.Ordinal));
        Assert.Equal((MethodologyResultReads.ColumnKey, "RESX"), (blocker.MessageKey, blocker.Params!["column"]));
    }

    /// <summary>In a package too, a calculated row with its own formula is not read by the formula of the column.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_import_knows_the_formulas_of_the_rows(bool ownFormula)
    {
        var package = TemplateImportPlannerTests.Package();
        var sheet = package.TemplateVersion.Sheets[0];
        var table = sheet.Tables[0];
        var month = table.Columns[0] with { Code = "JANX", Ordinal = 1, DataType = CellDataType.Decimal, IsMonthColumn = true, MonthNumber = 1 };
        var target = month with { Code = "OUTX", Ordinal = 2, DataType = CellDataType.Formula, IsMonthColumn = false, MonthNumber = null };
        var added = table with
        {
            Code = "ADDED",
            Ordinal = 90,
            LayoutKind = TableLayoutKind.MonthsInColumns,
            RowMode = TableRowMode.Fixed,
            HeaderGroups = [],
            Columns = [month, target],
            Rows = [new TemplatePackageRowDto("TOTALX", 1, table.NameL10n, RowKind.Item, null, false, null, null, CalculationRole: RowCalculationRole.Calculated)],
            Formulas =
            [
                Formula(FormulaScope.Column, null, "[JANX] + 1"),
                .. ownFormula ? [Formula(FormulaScope.Cell, "TOTALX", "1")] : Array.Empty<TemplatePackageFormulaDto>(),
            ],
            ValidationRules = [],
            MonthInputAliases = [],
            RowExclusion = null,
        };
        var asked = package with
        {
            TemplateVersion = package.TemplateVersion with { Sheets = [sheet with { Tables = [.. sheet.Tables, added] }, .. package.TemplateVersion.Sheets.Skip(1)] },
        };

        var blockers = TemplateImportPlanner.Plan(asked, TemplateImportPlannerTests.SameState(asked), accept: null, Engine).Blockers;

        Assert.Equal(!ownFormula, blockers.Any(b => b.MessageKey == MethodologyResultReads.RowKey));

        static TemplatePackageFormulaDto Formula(FormulaScope scope, string? row, string expression)
            => new(scope, "OUTX", row, ExpressionDialect.Template, expression, false, false, false);
    }

    private static IReadOnlyList<Ecr.Expressions.Parsing.ExpressionDiagnostic> Run(string expression, string? ownRow = null, bool calculatedRow = false)
    {
        var (version, main) = Version(calculatedRow);
        var formula = new FormulaDef(main.Id, ownRow is null ? FormulaScope.Column : FormulaScope.Cell, expression, ExpressionDialect.Template);
        var column = main.Columns.Single(c => c.Code == "OUT").Id;
        if (ownRow is null)
        {
            formula.AssignColumn(column);
        }
        else
        {
            formula.AssignCell(main.Rows.Single(r => r.RowKeyValue == ownRow).Id, column);
        }

        main.AddFormula(formula);
        return PublishChecks.Run(version, Engine);
    }

    /// <summary>Main (fixed), Other (fixed) and Free (people add rows), each with a column that a methodology fills.</summary>
    private static (TemplateVersion Version, TableDef Main) Version(
        bool calculatedRow, TableRowMode mode = TableRowMode.Fixed)
    {
        var builder = new TemplateBuilder();
        var sheet = builder.Sheet("Air");
        var main = builder.Table(sheet, "Main", mode);
        builder.Column(main, "Jan", isMonthColumn: true);
        builder.Column(main, "NOTE");
        builder.Column(main, "RES", CellDataType.Calculated);
        builder.Column(main, "OUT", CellDataType.Formula);
        foreach (var key in new[] { "R1", "R2", "R3" })
        {
            builder.Row(main, key);
        }

        if (calculatedRow)
        {
            builder.Row(main, "F_Total");
        }

        var other = builder.Table(sheet, "Other");
        builder.Column(other, "TOTAL", CellDataType.Calculated);
        builder.Row(other, "O1");
        var free = builder.Table(sheet, "Free", TableRowMode.Dynamic, TableLayoutKind.PerPeriodInstance);
        builder.Column(free, "OK");
        builder.Column(free, "TOTAL", CellDataType.Calculated);
        return (builder.Version(), main);
    }
}
