using Ecr.Application.Calculations.RowExclusion;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Documents.RequiredInputs;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ R3 row-active-condition F2: правило ТАБЛИЦІ «Rows excluded when» (AC-6 обов'язковий статус, AC-8 дефолт для legacy) і
/// дрібні AC-11/AC-12 огляду F1 — у переліку таблиці, воротах PATCH і провайдері.
/// </summary>
/// <remarks>
/// Мутації (локально, не комітити; «build OK»): (1) у <c>RowStatusRequirement.IsMissing</c> повернути <c>false</c> —
/// червоніють F2_AC6_*; (2) у <c>PatchCellsHandler.EvaluateRequiredInputs</c> повернути «стерто = записано» — червоніє F2_AC11;
/// (3) у <c>MethodologyRequiredInputs.EvaluateRow</c> прибрати гілку <c>NotMatched</c> — червоніє F2_AC12; (4) у провайдері
/// legacy без прапорця → <c>RowExclusionRule.None</c> — червоніє F2_AC8.
/// </remarks>
public sealed partial class PatchCellsTests
{
    private const string ScriptWhereStatusNoActive =
        "rows from Main where row.Status == entry(\"EQUIPSTATUS\", \"running\");\noutput Y: kg = 1;\n";

    private TableDef ArrangeTableRule(bool statusRequired, string script = ScriptWithActiveWhen, string? defaultRowKey = null)
    {
        var (_, table, _) = ArrangeScriptExclusion(script, containerFilter: false, defaultRowKey: defaultRowKey);
        table.SetRowExclusion(new TableRowExclusion("Status", [ExclRunningEntry], EmptyIsExcluded: true, StatusRequired: statusRequired));
        return table;
    }

    private (RequiredInputsScanner Scanner, TemplateVersionSnapshot Snapshot) TableRuleScanner()
    {
        var snapshot = _metadata.GetAsync(2, CancellationToken.None).GetAwaiter().GetResult();
        return (new RequiredInputsScanner(_methodologies, _periods, rowExclusion: _exclusionOverride), snapshot);
    }

    /// <summary>AC-6: рядок із введеними даними і порожнім статусом — «Required» на статусі (Error подання); правило без прапорця — тиша.</summary>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC6")]
    [InlineData(true, "absent", true)]
    [InlineData(true, "running", false)]
    [InlineData(false, "absent", false)]
    public async Task F2_AC6_статус_правила_таблиці_обовязковий_у_рядку_з_даними(bool statusRequired, string status, bool flagged)
    {
        var table = ArrangeTableRule(statusRequired);
        var (scanner, snapshot) = TableRuleScanner();
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);
        Assert.NotNull(plan);

        var messages = RequiredInputsScanner.Scan(plan!, table, snapshot.ColumnsById, RowCells(status), Rows1, "en");

        var statusMessage = messages.SingleOrDefault(m => m.RowKey == "R1" && m.ColumnCode == "Status");
        Assert.Equal(flagged, statusMessage is not null);
        if (flagged)
        {
            Assert.Equal("ECR-CALC-0437", statusMessage!.RuleCode);
            Assert.Equal(ValidationSeverity.Error, statusMessage.Severity);
            Assert.False(statusMessage.BlocksSave);
            Assert.Equal(Ecr.Application.Validation.ValidationMessageTemplates.RowStatusRequired, statusMessage.MessageKey);
        }
    }

    /// <summary>AC-6 (Q4): рядок, чиї «дані» — лише формула шаблону (колонкова), статусу не потребує; дефолт статусу — теж заповнено.</summary>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC6")]
    [InlineData("formula")]
    [InlineData("default")]
    public async Task F2_AC6_формульний_рядок_і_дефолт_статусу_без_позначки(string kind)
    {
        var table = ArrangeTableRule(statusRequired: true, defaultRowKey: kind == "default" ? "R1" : null);
        if (kind == "formula")
        {
            var formula = new FormulaDef(3, FormulaScope.Column, "1", ExpressionDialect.Template);
            typeof(FormulaDef).GetProperty(nameof(FormulaDef.ColumnDefId))!.SetValue(formula, VolumeColumnId);
            table.AddFormula(formula);
        }

        var (scanner, snapshot) = TableRuleScanner();
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);

        var messages = RequiredInputsScanner.Scan(plan!, table, snapshot.ColumnsById, RowCells("absent"), Rows1, "en");

        Assert.DoesNotContain(messages, m => m.ColumnCode == "Status");
    }

    /// <summary>AC-6/AC-5: ворота PATCH — позначка статусу у відповіді одразу, збереження НЕ блокується.</summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC6")]
    public async Task F2_AC6_PATCH_рядок_з_даними_без_статусу_зберігається_і_несе_позначку_статусу()
    {
        ArrangeTableRule(statusRequired: true);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.Contains(response.Validation, m => m.RowKey == "7001001" && m.ColumnCode == "Status" && m.RuleCode == "ECR-CALC-0437");
    }

    /// <summary>
    /// AC-11: стирання статусу в тому ж пакеті (DELETE комірки) — «запису немає», тож дефолт рядка RUNNING (B175) діє, як у
    /// зрізі розрахунку: рядок рахується, порожній обов'язковий вхід блокує збереження.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC11")]
    public async Task F2_AC11_PATCH_стерти_статус_у_пакеті_дефолт_RUNNING_як_у_розрахунку()
    {
        ArrangeScriptExclusion(ScriptWithActiveWhen, containerFilter: false, defaultRowKey: "7001001");
        _access.CanEditCellsAsync(
                   Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(),
                   Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>
               {
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, VolumeColumnId)] = EditDecision.Allow(),
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, ExclStatusColumnId)] = EditDecision.Allow(),
               });

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m), new PatchCell("Status", null)])),
                CancellationToken.None));

        Assert.Equal("ECR-CALC-0437", error.ErrorCode);
    }

    /// <summary>AC-12: рядок, який скрипт не вибирає (<c>where</c> не збігся — NotMatched), не має вимог методології.</summary>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC12")]
    [InlineData("running", true)]
    [InlineData("inactive", false)]
    public async Task F2_AC12_рядок_поза_where_скрипта_без_вимог(string status, bool required)
    {
        var (scanner, table, snapshot) = ArrangeScriptExclusion(ScriptWhereStatusNoActive, containerFilter: false);
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);

        var messages = RequiredInputsScanner.Scan(plan!, table, snapshot.ColumnsById, RowCells(status), Rows1, "en");

        Assert.Equal(required, messages.Any(m => m.RowKey == "R1" && m.ColumnCode == "Category"));
    }

    /// <summary>AC-8: legacy-версія без власного прапорця успадковує правило таблиці; з прапорцем — власне (перевизначення).</summary>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC8")]
    [InlineData(false, ExclInactiveEntry, RowExclusionOutcome.ExcludedInactive)]
    [InlineData(false, ExclRunningEntry, RowExclusionOutcome.Included)]
    [InlineData(true, ExclInactiveEntry, RowExclusionOutcome.Included)]
    public async Task F2_AC8_legacy_без_прапорця_успадковує_правило_таблиці(bool ownFilter, long status, RowExclusionOutcome expected)
    {
        ArrangeTableRule(statusRequired: false);
        var legacy = Substitute.For<IRowActivityFilterSource>();
        if (ownFilter)
        {
            // Власний прапорець методології: «рахується» інактивний запис (перевизначення правила таблиці).
            legacy.ResolveForMethodologiesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<int, RowActivityFilterResolution?>
                {
                    [100] = new(
                        ExclInactiveEntry.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        new Dictionary<int, IReadOnlyList<int>> { [3] = [ExclStatusColumnId] }),
                });
        }

        var provider = new RowExclusionProvider(_methodologies, legacy, _metadata, _registries);
        var rules = await provider.ForVersionsAsync(
            2, 3, [new RowExclusionVersion(_lastMethodology.Version.Id, 100, MethodologyEngine.Formulas)], CancellationToken.None);

        Assert.Equal(
            expected,
            rules[_lastMethodology.Version.Id].Classify(c => c == ExclStatusColumnId ? status.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
    }

    /// <summary>AC-5: перелік таблиці називає колонки, від яких залежить «рядок рахується» (клієнт перечитує перелік після їх зміни).</summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC5")]
    public async Task F2_AC5_перелік_називає_колонку_статусу_як_колонку_виключення()
    {
        var (scanner, table, _) = ArrangeScriptExclusion(ScriptWithActiveWhen, containerFilter: false);
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);

        Assert.Equal(["Status"], GetRequiredInputsHandler.ExclusionColumnsOf(plan!, table));
    }

    /// <summary>AC-8 (N1): версія-скрипт правила таблиці НЕ успадковує — відсутній <c>active when</c> = усі рядки, як і доти.</summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC8")]
    public async Task F2_AC8_скрипт_без_active_when_не_успадковує_правило_таблиці()
    {
        ArrangeTableRule(statusRequired: false, script: ScriptWithoutActiveWhen);
        var provider = new RowExclusionProvider(_methodologies, Substitute.For<IRowActivityFilterSource>(), _metadata, _registries);

        var rules = await provider.ForVersionsAsync(
            2, 3, [new RowExclusionVersion(_lastMethodology.Version.Id, 100, MethodologyEngine.Script)], CancellationToken.None);

        Assert.Equal(
            RowExclusionOutcome.Included,
            rules[_lastMethodology.Version.Id].Classify(c => c == ExclStatusColumnId ? ExclInactiveEntry.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
    }
}
