using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>J01: changed default values of a row are said column by column in the preview of a move.</summary>
/// <remarks>
/// Mutations: leave out <c>?? source?.DefaultValue</c> - the default of the column is red; pair the columns by code only - the renamed column is
/// red; leave out <c>MaxColumns</c> or <c>MaxLength</c> - the long text is red.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed class VersionMigrationDefaultTextsTests
{
    private const int States = 40;

    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();

    public VersionMigrationDefaultTextsTests()
    {
        var percent = new UnitRef(11, "pct_vol", 7, SymbolL10n: new Dictionary<string, string> { ["en"] = "% vol", ["ru"] = "% об." });
        _units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase) { [percent.Code] = percent }, new Dictionary<string, int>()));
        IReadOnlyList<RegistryEntry> entries =
        [
            new(States, EcrCode.Create("RUN"), Name("Running", "Работает")),
            new(States, EcrCode.Create("STOP"), Name("Stopped", "Остановлен")),
        ];
        _registries.FindEntriesByCodesAsync(States, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(entries);
    }

    [Theory]
    [InlineData("en", "Flow: 1 → 2; State: Running → Stopped; Measure: — → % vol")]
    [InlineData("ru", "Расход: 1 → 2; Состояние: Работает → Остановлен; Единица: — → % об.")]
    public async Task Only_the_changed_columns_are_named_in_the_language_of_the_reader(string language, string expected)
    {
        var text = await TextAsync(
            language,
            new() { ["FLOW"] = "1", ["STATE"] = "RUN", ["NOTE"] = "same" },
            new() { ["FLOW"] = "2", ["STATE"] = "STOP", ["NOTE"] = "same", ["MEASURE"] = "pct_vol" });

        Assert.Equal(expected, text);
        await _registries.Received(1).FindEntriesByCodesAsync(
            Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A row without a value of its own shows the default of the column, and an empty one shows nothing.</summary>
    [Fact]
    public async Task The_default_of_the_column_is_what_the_row_had_and_an_empty_value_takes_it_away()
        => Assert.Equal("Flow: 5 → —", await TextAsync("en", null, new() { ["FLOW"] = "" }, columnDefault: "5"));

    [Fact]
    public async Task A_column_with_a_new_code_is_one_line()
        => Assert.Equal("Flow: 1 → 2", await TextAsync("en", new() { ["FLOW"] = "1" }, new() { ["FLOW_NEW"] = "2" }, targetFlow: "FLOW_NEW"));

    [Fact]
    public async Task A_code_no_registry_knows_stays_and_a_column_that_is_gone_has_its_code()
        => Assert.Equal(
            "State: Running → LOST; GONE: x → —",
            await TextAsync("en", new() { ["STATE"] = "RUN", ["GONE"] = "x" }, new() { ["STATE"] = "LOST" }));

    [Fact]
    public async Task A_long_text_is_shortened()
    {
        var many = Enumerable.Range(1, 7).ToDictionary(i => $"X{i}", _ => new string('a', 200));

        var text = await TextAsync("en", null, many);

        var value = new string('a', VersionMigrationDefaultTexts.MaxLength - 1) + "…";
        Assert.Equal(string.Join("; ", Enumerable.Range(1, 5).Select(i => $"X{i}: — → {value}")) + "; … (+2)", text);
    }

    private async Task<string?> TextAsync(
        string language, Dictionary<string, string>? before, Dictionary<string, string>? after, string? columnDefault = null, string targetFlow = "FLOW")
    {
        var from = Version(1, 100, "FLOW", columnDefault, before);
        var to = Version(2, 200, targetFlow, columnDefault, after);
        IReadOnlyList<VersionMigrationTableRename>? renames = targetFlow == "FLOW"
            ? null
            : [new VersionMigrationTableRename("S", "T", "T", [new VersionMigrationColumnRename("FLOW", targetFlow)])];
        var plan = VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>(), renames);

        var items = await VersionMigrationDefaultTexts.ResolveAsync(
            plan.Items, from, to, plan, _units, _registries, language, CancellationToken.None);

        Assert.Equal(plan.Items.Count, items.Count);
        var item = Assert.Single(items, i => i.Path == "S.T#R1");
        Assert.Equal((VersionMigrationDefaultTexts.RowDefaultsField, null), (item.Field, item.OldValue));
        return item.NewValue;
    }

    private static TemplateVersionSnapshot Version(int id, int firstId, string flow, string? flowDefault, Dictionary<string, string>? defaults)
    {
        var builder = new TemplateBuilder { TemplateVersionId = id, NextId = firstId };
        var table = builder.Table(builder.Sheet("S"), "T", layout: TableLayoutKind.PerPeriodInstance);
        Named(builder.Column(table, flow), "Flow", "Расход").SetPresentation(flowDefault, displayFormat: null, styleId: null);
        Named(builder.Column(table, "STATE", CellDataType.Lookup), "State", "Состояние").SetLookup(States);
        Named(builder.Column(table, "NOTE", CellDataType.String), "Note", "Примечание");
        Named(builder.Column(table, "MEASURE", CellDataType.Unit), "Measure", "Единица");
        builder.Row(table, "R1").SetCellDefaults(defaults);
        return builder.Build();
    }

    private static ColumnDef Named(ColumnDef column, string en, string ru)
    {
        typeof(ColumnDef).GetProperty(nameof(ColumnDef.HeaderL10n))!.SetValue(column, Name(en, ru));
        return column;
    }

    private static LocalizedText Name(string en, string ru) => new(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru });
}
