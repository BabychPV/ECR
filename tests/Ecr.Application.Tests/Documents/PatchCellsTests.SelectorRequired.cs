using Ecr.Application.Documents.RequiredInputs;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ selector-required (P-1204-TYPE-EQUIPMENT-BLOCK, людина 04.12: стерла «Type of equipment» в активному рядку — «не бачу
/// Required»): колонка <c>where</c> скрипта, заведена методологом як Block, ПОРОЖНЯ в активному рядку — «Required» (block) у
/// переліку таблиці й у поданні (той самий <c>RequiredInputsScanner.Scan</c> → <c>MethodologyRequiredInputs.EvaluateRow</c>).
/// </summary>
/// <remarks>
/// Мутація (AC-5, локально): у <c>MethodologyRequiredInputs.EvaluateRow</c> прибрати гілку <c>SelectorBlockInputs</c> — червоніють
/// AC-0 і AC-4.
/// </remarks>
public sealed partial class PatchCellsTests
{
    private const string ScriptWithSelector =
        "rows from Main where row.Category == \"Gas\" active when row.Status == entry(\"EQUIPSTATUS\", \"running\");\noutput Y: kg = 1;\n";

    private static CellRecord[] SelectorRowCells(string status, string? category)
    {
        List<CellRecord> cells = [.. RowCells(status)];
        if (category is not null)
        {
            cells.Add(Cell(1, 12, new CellValueData { ValueString = category }));
        }

        return [.. cells];
    }

    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "selector-required")]
    [InlineData("running", null, RequiredInputSeverity.Block, true)]    // AC-0: активний, фільтр порожній, Block
    [InlineData("running", "Coal", RequiredInputSeverity.Block, false)] // AC-1: заповнений чужим значенням — NoMatchingRule, не Required
    [InlineData("inactive", null, RequiredInputSeverity.Block, false)]  // AC-2: неактивний рядок
    [InlineData("running", null, RequiredInputSeverity.Warn, false)]    // AC-3: Warn — без змін
    public async Task Selector_порожня_колонка_where_з_Block_в_активному_рядку_Required(
        string status, string? category, RequiredInputSeverity severity, bool required)
    {
        var (scanner, table, snapshot) = ArrangeScriptExclusion(ScriptWithSelector, containerFilter: false, severity: severity);
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);
        Assert.NotNull(plan);

        var messages = RequiredInputsScanner.Scan(plan!, table, snapshot.ColumnsById, SelectorRowCells(status, category), Rows1, "en");

        Assert.Equal(
            required,
            messages.Any(m => m.RowKey == "R1" && m.ColumnCode == "Category" && m.Severity == ValidationSeverity.Error));
        if (!required)
        {
            Assert.DoesNotContain(messages, m => m.ColumnCode == "Category" && m.Severity == ValidationSeverity.Error);
        }
    }

    private const string ScriptWithKeyExclusion =
        "rows from Main where row.key != \"R1\" && row.Category == \"Gas\" active when row.Status == entry(\"EQUIPSTATUS\", \"running\");\noutput Y: kg = 1;\n";

    /// <summary>
    /// AC-2b: активний рядок, який методологія виключає ЯВНО умовою на <c>row.key</c>, з порожнім Block-фільтром — без «Required»
    /// (його не рахує ніхто); той самий рядок під іншим ключем — «Required» (контроль, що гілку досягнуто).
    /// </summary>
    /// <remarks>Мутація: у EvaluateRow прибрати умову <c>ExcludedByKey</c> — червоніє «R1».</remarks>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "selector-required")]
    [InlineData("R1", false)]
    [InlineData("R2", true)]
    public async Task Selector_AC2b_рядок_виключений_умовою_на_row_key_без_Required(string rowKey, bool required)
    {
        var (scanner, table, snapshot) = ArrangeScriptExclusion(ScriptWithKeyExclusion, containerFilter: false);
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);
        var rows = new Dictionary<string, long>(StringComparer.Ordinal) { [rowKey] = 1 };

        var messages = RequiredInputsScanner.Scan(plan!, table, snapshot.ColumnsById, SelectorRowCells("running", null), rows, "en");

        Assert.Equal(required, messages.Any(m => m.ColumnCode == "Category" && m.Severity == ValidationSeverity.Error));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "selector-required")]
    public async Task Selector_AC4_подання_блокується_тим_самим_шляхом_що_й_звичайний_Block()
    {
        var (scanner, table, snapshot) = ArrangeScriptExclusion(ScriptWithSelector, containerFilter: false);
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None, snapshot);

        // Той самий виклик, що SubmitSheetHandler: стеля + фільтр Error (ECR-SUB-4221 будується з цих повідомлень).
        var listed = RequiredInputsScanner.Scan(
            plan!, table, snapshot.ColumnsById, SelectorRowCells("running", null), Rows1, "en",
            100, m => m.Severity == ValidationSeverity.Error, out var total);

        Assert.Equal(1, total);
        var message = Assert.Single(listed);
        Assert.Equal("ECR-CALC-0437", message.RuleCode);
        Assert.Equal("Category", message.ColumnCode);
        Assert.False(message.BlocksSave);
    }
}
