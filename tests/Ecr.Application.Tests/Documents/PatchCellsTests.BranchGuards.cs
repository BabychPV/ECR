using Ecr.Application.Calculations;
using Ecr.Application.Documents.RequiredInputs;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ integ-ms-script-rules (людина: «правильніше блокувати лише тоді, коли гілка справді виконується для рядка, а інакше нічого
/// не вимагати»): поле, яке скрипт читає лише в гілці, вимагається від рядка, лише коли умова гілки для нього істинна;
/// порожнє поле самої умови — вимога до нього; нерозпізнана умова — попередження. Синтетична методологія з тесту (AC-U).
/// </summary>
/// <remarks>
/// Мутації (локально): (1) у <c>EvaluateRow</c> не перевіряти <c>Guard</c> (кожна гілка виконується) — червоні «гілка не
/// виконується» й «умова з порожнім полем»; (2) у <c>ColumnIds</c> не додавати колонки умов — червоний «кількість звернень»
/// (умова не бачить значення).
/// </remarks>
public sealed partial class PatchCellsTests
{
    private const string GuardScript = "rows from Main;\noutput O : t = row.Volume > 10 ? (row.Category == \"x\" ? 1 : 2) : 0;\n";

    private async Task<(RequiredInputPlan Plan, TableDef Table, TemplateVersionSnapshot Snapshot)> GuardPlanAsync(bool withGuards)
    {
        WithMethodology(
            RequiredInputSeverity.Block, engine: MethodologyEngine.Script, withRule: true, requiredColumnId: VolumeColumnId);
        var versionId = _lastMethodology.Version.Id;
        var compiled = ScriptCompiler.Compile(GuardScript, new ScriptCompileOptions(NumericMode.Strict, false));
        Assert.True(compiled.Diagnostics.Count == 0, string.Join("; ", compiled.Diagnostics.Select(d => d.Code)));
        var set = ScriptBranchGuards.Of(compiled.Script!, null);
        _methodologies.GetReadFieldsOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<MethodologyReadFieldInfo>>(
                      [
                          new(versionId, "", false, true, withGuards ? set.Conditions : null),
                          new(versionId, "Category", false, true, withGuards ? set.Fields["Category"] : null),
                          new(versionId, "Volume", false, false),
                      ]));
        var snapshot = await _metadata.GetAsync(2, CancellationToken.None);
        var table = snapshot.Sheets[0].Tables[0];
        var plan = await new RequiredInputsScanner(_methodologies, _periods).PlanAsync(700, Period, 2, table, CancellationToken.None);
        Assert.NotNull(plan);
        return (plan!, table, snapshot);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Гілка_виконується_поле_гілки_вимагається_не_виконується_нічого()
    {
        var (plan, table, snapshot) = await GuardPlanAsync(withGuards: true);
        var rowIds = new Dictionary<string, long>(StringComparer.Ordinal) { ["R1"] = 1, ["R2"] = 2 };
        CellRecord[] cells =
        [
            Cell(1, VolumeColumnId, new CellValueData { ValueNumeric = 12m }), // гілка виконується, Category порожня
            Cell(2, VolumeColumnId, new CellValueData { ValueNumeric = 5m }),  // гілка не виконується
        ];

        var messages = RequiredInputsScanner.Scan(plan, table, snapshot.ColumnsById, cells, rowIds, "en")
            .Where(m => m.ColumnCode == "Category")
            .ToList();

        var only = Assert.Single(messages);
        Assert.Equal("R1", only.RowKey);
        Assert.Equal(ValidationSeverity.Error, only.Severity);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Без_дозаписаної_умови_мігрована_версія_як_доти_Block_на_кожен_рядок()
    {
        var (plan, table, snapshot) = await GuardPlanAsync(withGuards: false);
        var rowIds = new Dictionary<string, long>(StringComparer.Ordinal) { ["R1"] = 1, ["R2"] = 2 };
        CellRecord[] cells =
        [
            Cell(1, VolumeColumnId, new CellValueData { ValueNumeric = 12m }),
            Cell(2, VolumeColumnId, new CellValueData { ValueNumeric = 5m }),
        ];

        var messages = RequiredInputsScanner.Scan(plan, table, snapshot.ColumnsById, cells, rowIds, "en")
            .Where(m => m.ColumnCode == "Category")
            .ToList();

        Assert.Equal(2, messages.Count);
        Assert.All(messages, m => Assert.Equal(ValidationSeverity.Error, m.Severity));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Кількість_звернень_до_сховища_не_залежить_від_умов_і_числа_рядків()
    {
        _methodologies.ClearReceivedCalls();
        await GuardPlanAsync(withGuards: false);
        var without = _methodologies.ReceivedCalls().Count();

        _methodologies.ClearReceivedCalls();
        var (plan, table, snapshot) = await GuardPlanAsync(withGuards: true);
        Assert.Equal(without, _methodologies.ReceivedCalls().Count());

        // Колонки умов — у пакетному читанні плану (ті самі колонки, що й вимоги): батч рядків звернень не робить.
        Assert.Contains(VolumeColumnId, plan.ColumnIds);
        _methodologies.ClearReceivedCalls();
        _periods.ClearReceivedCalls();
        var rowIds = Enumerable.Range(1, 1000).ToDictionary(i => "R" + i, i => (long)i, StringComparer.Ordinal);
        CellRecord[] cells = [.. Enumerable.Range(1, 1000).Select(i => Cell(i, VolumeColumnId, new CellValueData { ValueNumeric = i % 2 == 0 ? 12m : 5m }))];
        var messages = RequiredInputsScanner.Scan(plan, table, snapshot.ColumnsById, cells, rowIds, "en")
            .Where(m => m.ColumnCode == "Category")
            .ToList();
        Assert.Equal(500, messages.Count);
        Assert.Empty(_methodologies.ReceivedCalls());
        Assert.Empty(_periods.ReceivedCalls());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Порожнє_поле_умови_вимагається_саме_нерозпізнана_умова_попереджає()
    {
        const int Kind = 30;
        const int Factor = 31;
        var compiled = ScriptCompiler.Compile(
            "rows from Main;\nconst m : one = {\n  a: 1,\n};\noutput O : t = row.K == \"Gas\" ? row.F : 0;\noutput P : t = m[row.K] > 0 ? row.G : 0;\n",
            new ScriptCompileOptions(NumericMode.Strict, false));
        Assert.True(compiled.Diagnostics.Count == 0, string.Join("; ", compiled.Diagnostics.Select(d => d.Code)));
        var set = ScriptBranchGuards.Of(compiled.Script!, null);
        var bound = BranchGuard.Parse(set.Conditions)!.Bind(code => code switch
        {
            "K" => (Kind, GuardColumnKind.Text),
            "F" => (Factor, GuardColumnKind.Number),
            "G" => (32, GuardColumnKind.Number),
            _ => null,
        });
        var applicable = new ApplicableMethodology(
            "SYNTH",
            [],
            [
                new LocalizedRequiredInput(Factor, Factor, true, RequiredInputSeverity.Block, null, Derived: true,
                    Guard: new RequiredInputGuard(bound, BranchGuard.ParsePaths(set.Fields["F"])!)),
                new LocalizedRequiredInput(32, 32, true, RequiredInputSeverity.Block, null, Derived: true,
                    Guard: new RequiredInputGuard(bound, BranchGuard.ParsePaths(set.Fields["G"])!)),
            ],
            null,
            MatchesEveryRow: true);

        var messages = MethodologyRequiredInputs
            .EvaluateRow([applicable], [Kind, Factor, 32], _ => null, _ => false, humanBatch: true)
            .Messages(1, new Dictionary<int, ColumnDef>(), "R1", "en")
            .ToList();

        Assert.Equal(ValidationSeverity.Error, Assert.Single(messages, m => m.ColumnCode == "30").Severity);
        Assert.DoesNotContain(messages, m => m.ColumnCode == "31");
        Assert.Equal(ValidationSeverity.Warning, Assert.Single(messages, m => m.ColumnCode == "32").Severity);
    }
}
