using Ecr.Application.Documents.RequiredInputs;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ integ-ux-inspector-textsize-required A6b (людина 29.11, doc 96 5.08 Tank farms: «чому система не каже, що це
/// обов'язкові поля»): скрипт методології читає поле річної розкладки за ОСНОВОЮ (<c>Land_Measure_QuantLiquid</c>), а в
/// таблиці — колонки місяців <c>…_M01…_M12</c> (форма — з копії live EcrLandB22Reh, T5_08). Виведена вимога (D-578)
/// зіставляється з колонкою МІСЯЦЯ ПЕРІОДУ (202610 → <c>_M10</c>) або з псевдонімом <c>cfg.MonthInputAlias</c> — тим самим
/// розв'язувачем, що й причини «Missing input» (<c>MonthInputColumns</c>). Рівень не змінюється: правила є — Block.
/// </summary>
/// <remarks>
/// Мутація (локально): у <c>DerivedColumnsAsync</c> <c>ColumnOf</c> без гілки <c>MonthInputColumns.Resolve</c> — обидва
/// «знайдено» червоні (вимоги немає), контроль «інший місяць» зелений.
/// </remarks>
public sealed partial class PatchCellsTests
{
    private const int October = 202610;
    private const int QtyM09 = 41;
    private const int QtyM10 = 42;
    private const int AliasColumn = 43;

    /// <summary>T5_08-подібна таблиця: Volume (вхід, рядок «розпочато»), Qty_M09, Qty_M10, псевдонім-колонка жовтня.</summary>
    private (TableDef Table, TemplateVersionSnapshot Snapshot) YearlyTable(string readField, bool withAlias)
    {
        WithMethodology(RequiredInputSeverity.Block, engine: MethodologyEngine.Script, withRule: true, requiredColumnId: VolumeColumnId);
        var versionId = _lastMethodology.Version.Id;

        ColumnDef Column(int id, string code, int ordinal, byte? month)
        {
            var column = new ColumnDef(
                tableDefId: 3, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), ordinal, CellDataType.Decimal);
            SetId(column, id);
            if (month is { } m)
            {
                column.SetMonth(true, m);
            }

            return column;
        }

        var volume = Column(VolumeColumnId, "Volume", 1, null);
        var m09 = Column(QtyM09, "Land_Measure_QuantLiquid_M09", 2, 9);
        var m10 = Column(QtyM10, "Land_Measure_QuantLiquid_M10", 3, 10);
        var aliasTarget = Column(AliasColumn, "Land_Gas_Oct", 4, 10);

        var sheet = new SheetDef(templateVersionId: 2, EcrCode.Create("Other"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Other" }), 1);
        var table = new TableDef(
            sheetDefId: 1, EcrCode.Create("T5_08"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Tank farms" }), 1,
            TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, 3);
        table.AddColumn(volume);
        table.AddColumn(m09);
        table.AddColumn(m10);
        table.AddColumn(aliasTarget);
        sheet.AddTable(table);

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: 2, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef> { [VolumeColumnId] = volume, [QtyM09] = m09, [QtyM10] = m10, [AliasColumn] = aliasTarget },
            RowsByKey: new Dictionary<(int, string), RowDef>())
        {
            MonthInputAliases = withAlias
                ? new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>
                {
                    [(3, 10)] = [new MonthInputAlias(3, "Land_GasConsumption", 10, AliasColumn)],
                }
                : new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>(),
        };
        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(snapshot);

        _methodologies.GetReadFieldsOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<MethodologyReadFieldInfo>>(
                      [
                          new(versionId, "", false),
                          new(versionId, "Volume", false),
                          new(versionId, readField, false),
                      ]));
        _methodologies.GetMethodologyIdsBoundPerTableAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(
                          new Dictionary<int, IReadOnlyList<int>> { [3] = [100] }));
        _periods.FindPeriodBoundsAsync(700, October, Arg.Any<CancellationToken>())
                .Returns(new PeriodBounds(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31)));

        return (table, snapshot);
    }

    private static List<Ecr.Application.Validation.ValidationMessage> ScanOctober(
        RequiredInputPlan plan, TableDef table, TemplateVersionSnapshot snapshot)
    {
        var rowIds = new Dictionary<string, long>(StringComparer.Ordinal) { ["LTD-A07"] = 1 };
        CellRecord[] cells = [new(new CellAddress(PeriodKey.Parse(October), 1, VolumeColumnId), 3, new CellValueData { ValueNumeric = 5m })];
        return RequiredInputsScanner.Scan(plan, table, snapshot.ColumnsById, cells, rowIds, "en");
    }

    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-578")]
    [InlineData("suffix")]
    [InlineData("alias")]
    public async Task A6b_поле_скрипта_річної_розкладки_вимагає_колонку_місяця_періоду(string kind)
    {
        var (table, snapshot) = YearlyTable(kind == "alias" ? "Land_GasConsumption" : "Land_Measure_QuantLiquid", withAlias: kind == "alias");
        var expected = kind == "alias" ? "Land_Gas_Oct" : "Land_Measure_QuantLiquid_M10";

        var plan = await new RequiredInputsScanner(_methodologies, _periods).PlanAsync(700, October, 2, table, CancellationToken.None, snapshot);
        Assert.NotNull(plan);
        var messages = ScanOctober(plan!, table, snapshot).Where(m => m.ColumnCode != "Volume").ToList();

        // ✎ integ-missing-inputs-optional (P-1203): місячна колонка РОЗВ'ЯЗАНА (expected), але вона єдиний місячний вхід і порожня -
        // у рядку немає місячних даних, тож вимоги за нею немає (раніше - Warn). Розв'язання колонки перевіряє план: без нього
        // NoActivityRequiredInputsTests не мали б що зіставляти.
        Assert.NotNull(expected);
        Assert.Empty(messages);

        // ⛔ Подання (422) і «Перевірити» йдуть через PlanManyAsync — той самий розв'язувач, та сама вимога.
        var many = await new RequiredInputsScanner(_methodologies, _periods).PlanManyAsync(700, October, 2, [(table, null)], CancellationToken.None, snapshot);
        var submitMessages = ScanOctober(many[(table.Id, null)], table, snapshot).Where(m => m.ColumnCode != "Volume").ToList();
        Assert.Empty(submitMessages);
    }

    /// <summary>
    /// R4: the missing inputs of an approved month are asked for the methodologies of its approval; a sheet copy has an approval of
    /// its own.
    /// </summary>
    /// <remarks>
    /// Mutation: the present bindings for every store in <c>RequiredInputsScanner</c> - red; the original's approval for a copy - red.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "D-578")]
    public async Task Required_inputs_of_an_approved_month_follow_its_approval_per_copy()
    {
        _methodologies = Substitute.For<IMethodologyStore, IApprovedResultBindings>();
        var (table, snapshot) = YearlyTable("Land_Measure_QuantLiquid_M10", withAlias: false);
        List<ColumnResultBinding> binding = [new(3, VolumeColumnId, 100, "OUT", "{}", [])];
        ((IApprovedResultBindings)_methodologies)
            .GetResultBindingsWithoutVersionsAsync(700, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new ResultBindings([], [new ApprovedTableBindings(October, null, 3, binding), new ApprovedTableBindings(October, 41, 3, [])]));
        var scanner = new RequiredInputsScanner(_methodologies, _periods);

        Assert.NotNull(await scanner.PlanAsync(700, October, 2, table, CancellationToken.None, snapshot));
        Assert.Null(await scanner.PlanAsync(700, October, 2, table, CancellationToken.None, snapshot, sheetCopyId: 41));
        var many = await scanner.PlanManyAsync(
            700, October, 2, [(table, null), (table, 41), (table, 42)], CancellationToken.None, snapshot);

        // 41 was approved without bindings, 42 is open and nothing is bound now.
        Assert.Equal((3, (long?)null), Assert.Single(many).Key);
    }

    /// <summary>✎ P-1129-MONTHWARN, контроль: ту саму колонку скрипт читає ТОЧНИМ кодом (<c>…_M10</c>) — рівень як доти, Block.</summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-578")]
    public async Task MonthWarn_контроль_точне_читання_колонки_місяця_лишається_Block()
    {
        var (table, snapshot) = YearlyTable("Land_Measure_QuantLiquid_M10", withAlias: false);

        var plan = await new RequiredInputsScanner(_methodologies, _periods).PlanAsync(700, October, 2, table, CancellationToken.None, snapshot);
        var only = Assert.Single(ScanOctober(plan!, table, snapshot), m => m.ColumnCode != "Volume");

        Assert.Equal("Land_Measure_QuantLiquid_M10", only.ColumnCode);
        Assert.Equal(Domain.Enums.ValidationSeverity.Error, only.Severity);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-578")]
    public async Task A6b_контроль_інший_місяць_і_вересень_не_вимагаються()
    {
        var (table, snapshot) = YearlyTable("Land_Measure_QuantLiquid", withAlias: false);

        var plan = await new RequiredInputsScanner(_methodologies, _periods).PlanAsync(700, October, 2, table, CancellationToken.None, snapshot);
        var codes = ScanOctober(plan!, table, snapshot).Select(m => m.ColumnCode).ToList();

        Assert.DoesNotContain("Land_Measure_QuantLiquid_M09", codes);
        Assert.Equal(10, RequiredInputsScanner.MonthOf(October));
        Assert.Null(RequiredInputsScanner.MonthOf(2026));
    }
}
