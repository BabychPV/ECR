using Ecr.Application.Calculations.RowExclusion;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Documents.RequiredInputs;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ R3 row-active-condition F1 — ЗМІНА ПОВЕДІНКИ (задокументована): обов'язкові входи (D-578), перелік таблиці й подання (422)
/// для версії-СКРИПТА виключають рядки рівно за <c>active when</c> скрипта — тим самим правилом, що й розрахунок
/// (<c>ScriptRowSelector</c>), через один провайдер <see cref="IRowExclusion"/>. До F1 вони читали прапорець контейнера
/// <c>Methodology.RowActivityFilter</c>, якого розрахунок для скрипта не читає: рядок, який розрахунок виключив, отримував
/// «Required» (скрин людини 29.11, doc 96 «6.11 Plantfield», Status = Inactive).
/// </summary>
/// <remarks>
/// Мутація (локально, не комітити): у <c>MethodologyRequiredInputs.EvaluateRow</c> прибрати пропуск
/// <c>RowExclusionRule.IsExcluded(…)</c> (обхід провайдера) — червоніють «inactive» і «empty».
/// </remarks>
public sealed partial class PatchCellsTests
{
    private const int ExclStatusColumnId = 14;
    private const long ExclRunningEntry = 77;
    private const long ExclInactiveEntry = 78;

    private const string ScriptWithActiveWhen =
        "rows from Main active when row.Status == entry(\"EQUIPSTATUS\", \"running\");\noutput Y: kg = 1;\n";

    private const string ScriptWithoutActiveWhen = "rows from Main;\noutput Y: kg = 1;\n";

    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F1")]
    [InlineData("running", true)]
    [InlineData("inactive", false)]
    [InlineData("empty", false)]
    public async Task F1_вимоги_скрипта_за_active_when_як_у_розрахунку_а_не_за_прапорцем_контейнера(string status, bool required)
    {
        // Прапорця контейнера НЕМАЄ (legacy-джерело порожнє) — до F1 рядок «inactive» отримував би «Required».
        var (scanner, table, snapshot) = ArrangeScriptExclusion(ScriptWithActiveWhen, containerFilter: false);
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);
        Assert.NotNull(plan);

        var messages = RequiredInputsScanner.Scan(plan!, table, snapshot.ColumnsById, RowCells(status), Rows1, "en");

        Assert.Equal(required, messages.Any(m => m.RowKey == "R1" && m.ColumnCode == "Category"));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F1")]
    public async Task F1_скрипт_без_active_when_рахує_всі_рядки_прапорець_контейнера_не_діє()
    {
        // Розрахунок скрипта без `active when` рахує й неактивний рядок (Match.cs: «нікого не виключає») — тож і вимога є,
        // хоч контейнер має прапорець D-425: його для скрипта не читає ніхто, крім legacy-шляху.
        var (scanner, table, snapshot) = ArrangeScriptExclusion(ScriptWithoutActiveWhen, containerFilter: true);
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);

        var messages = RequiredInputsScanner.Scan(plan!, table, snapshot.ColumnsById, RowCells("inactive"), Rows1, "en");

        Assert.Contains(messages, m => m.RowKey == "R1" && m.ColumnCode == "Category");
    }

    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F1")]
    [InlineData(ExclRunningEntry, RowExclusionOutcome.Included)]
    [InlineData(ExclInactiveEntry, RowExclusionOutcome.ExcludedInactive)]
    [InlineData(null, RowExclusionOutcome.ExcludedEmpty)]
    public async Task F1_провайдер_класифікує_рядок_скрипта_код_запису_без_регістру(long? status, RowExclusionOutcome expected)
    {
        ArrangeScriptExclusion(ScriptWithActiveWhen, containerFilter: false);
        var provider = new RowExclusionProvider(_methodologies, Substitute.For<IRowActivityFilterSource>(), _metadata, _registries);

        var rules = await provider.ForVersionsAsync(
            2, 3, [new RowExclusionVersion(_lastMethodology.Version.Id, 100, MethodologyEngine.Script)], CancellationToken.None);
        var rule = rules[_lastMethodology.Version.Id];

        Assert.True(rule.HasActivity);
        Assert.Equal([ExclStatusColumnId], rule.ColumnIds);
        Assert.Equal(
            expected,
            rule.Classify(c => c == ExclStatusColumnId ? status?.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
    }

    /// <summary>Провайдер для воріт PATCH у тестах F1 (<see cref="Handler"/>); <c>null</c> — як доти.</summary>
    private IRowExclusion? _exclusionOverride;

    /// <summary>
    /// ✎ R3 F1 (Q1 координатора): статус порожній (комірки НЕМАЄ), рядок має дефолт статусу RUNNING (B175) — розрахунок рахує
    /// його (зріз з дефолтами), тож і перелік, і подання вимагають входи. Явна порожнеча (запис IsEmpty) дефолту не має —
    /// рядок виключено, як і в розрахунку.
    /// </summary>
    /// <remarks>Мутація: <c>RowExclusionRule.Classify(valueOf, rowKey, isStored)</c> без дефолтів — червоніє «absent» тут і в PATCH.</remarks>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F1")]
    [InlineData("absent", true)]
    [InlineData("explicit-empty", false)]
    public async Task F1_Q1_порожній_статус_з_дефолтом_RUNNING_рахується_як_у_розрахунку(string status, bool required)
    {
        var (scanner, table, snapshot) = ArrangeScriptExclusion(ScriptWithActiveWhen, containerFilter: false, defaultRowKey: "R1");
        var plan = await scanner.PlanAsync(700, Period, 2, table, CancellationToken.None);
        CellRecord[] cells = status == "absent"
            ? [Cell(1, VolumeColumnId, new CellValueData { ValueNumeric = 5m })]
            : [Cell(1, VolumeColumnId, new CellValueData { ValueNumeric = 5m }), Cell(1, ExclStatusColumnId, new CellValueData { IsEmpty = true })];

        var messages = RequiredInputsScanner.Scan(plan!, table, snapshot.ColumnsById, cells, Rows1, "en");

        Assert.Equal(required, messages.Any(m => m.RowKey == "R1" && m.ColumnCode == "Category"));
    }

    /// <summary>✎ Q1: те саме у воротах PATCH — рядок із дефолтом RUNNING і без комірки статусу блокується порожнім входом.</summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F1")]
    public async Task F1_Q1_PATCH_рядок_з_дефолтом_RUNNING_без_комірки_статусу_блокується_порожнім_входом()
    {
        ArrangeScriptExclusion(ScriptWithActiveWhen, containerFilter: false, defaultRowKey: "7001001");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
                CancellationToken.None));

        Assert.Equal("ECR-CALC-0437", error.ErrorCode);
    }

    private static readonly Dictionary<string, long> Rows1 = new(StringComparer.Ordinal) { ["R1"] = 1 };

    private static CellRecord[] RowCells(string status)
    {
        List<CellRecord> cells = [Cell(1, VolumeColumnId, new CellValueData { ValueNumeric = 5m })];
        long? entry = status switch { "running" => ExclRunningEntry, "inactive" => ExclInactiveEntry, _ => null };
        if (entry is { } id)
        {
            cells.Add(Cell(1, ExclStatusColumnId, new CellValueData { ValueRegistryEntryId = id }));
        }

        return [.. cells];
    }

    /// <summary>Версія-скрипт без правил відбору з обов'язковою <c>Category</c>, таблиця «Main» з колонкою статусу 14.</summary>
    private (RequiredInputsScanner Scanner, TableDef Table, TemplateVersionSnapshot Snapshot) ArrangeScriptExclusion(
        string scriptText, bool containerFilter, string? defaultRowKey = null,
        RequiredInputSeverity severity = RequiredInputSeverity.Block)
    {
        WithMethodology(severity, engine: MethodologyEngine.Script, withRule: false);
        var versionId = _lastMethodology.Version.Id;

        var snapshot = _metadata.GetAsync(2, CancellationToken.None).GetAwaiter().GetResult();
        var table = snapshot.Sheets[0].Tables[0];
        var status = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Status"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Status" }), 3, CellDataType.Lookup);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(status, ExclStatusColumnId);
        table.AddColumn(status);
        var columns = new Dictionary<int, ColumnDef>(snapshot.ColumnsById) { [ExclStatusColumnId] = status };
        snapshot = snapshot with { ColumnsById = columns };
        if (defaultRowKey is not null)
        {
            // ✎ Q1: форма 4 рядків live (B175) — фіксований рядок із дефолтом статусу RUNNING, комірки статусу немає.
            status.SetLookup(5);
            var fixedRow = new RowDef(3, RowKey.Create(defaultRowKey), 1, new LocalizedText(new Dictionary<string, string> { ["en"] = "Fixed" }), RowKind.Item);
            fixedRow.SetCellDefaults(new Dictionary<string, string> { ["Status"] = "RUNNING" });
            typeof(TableDef).GetProperty(nameof(TableDef.RowMode))!.SetValue(table, TableRowMode.Mixed);
            table.AddRow(fixedRow);
            snapshot = snapshot with { RowsByKey = new Dictionary<(int, string), RowDef>(snapshot.RowsByKey) { [(3, defaultRowKey)] = fixedRow } };
        }

        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(snapshot);

        _methodologies.GetScriptAsync(versionId, Arg.Any<CancellationToken>())
            .Returns(new MethodologyScript(scriptText, null, MethodologyEngine.Script, false, NumericMode.Strict));

        var registry = new RegistryDef(EcrCode.Create("EQUIPSTATUS"), new LocalizedText(new Dictionary<string, string> { ["en"] = "s" }), false);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(registry, 5);
        var running = new RegistryEntry(5, EcrCode.Create("RUNNING"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Running" }));
        typeof(Entity<long>).GetProperty("Id")!.SetValue(running, ExclRunningEntry);
        _registries.FindDefinitionAsync("EQUIPSTATUS", Arg.Any<CancellationToken>()).Returns(registry);
        _registries.FindEntryByCodeAsync(5, "running", Arg.Any<CancellationToken>()).Returns(running);
        _registries.FindEntriesByCodesAsync(5, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([running]);

        // Прапорець контейнера (D-425) — лише для legacy-шляху; версії-скрипта він не стосується.
        var legacy = Substitute.For<IRowActivityFilterSource>();
        if (containerFilter)
        {
            var resolution = new RowActivityFilterResolution(
                ExclRunningEntry.ToString(System.Globalization.CultureInfo.InvariantCulture),
                new Dictionary<int, IReadOnlyList<int>> { [3] = [ExclStatusColumnId] });
            legacy.ResolveForMethodologiesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<int, RowActivityFilterResolution?> { [100] = resolution });
        }

        var provider = new RowExclusionProvider(_methodologies, legacy, _metadata, _registries);
        _exclusionOverride = provider;
        return (new RequiredInputsScanner(_methodologies, _periods, rowExclusion: provider), table, snapshot);
    }
}
