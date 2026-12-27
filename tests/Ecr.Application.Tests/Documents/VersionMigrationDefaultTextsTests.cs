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

/// <summary>J01: changed default values are said for a person in the preview of a move, those of a row column by column.</summary>
/// <remarks>
/// Mutations: leave out <c>?? source?.DefaultValue</c> - the default of the column is red; pair the columns by code only - the renamed column is
/// red; leave out <c>MaxColumns</c> or <c>MaxLength</c> - the long text is red; leave out one <c>IsHidden</c> - the hidden registry is red; leave out
/// <c>EnsureFreshAsync</c> or the members - the group with a hidden registry is red; look a
/// unit up by its code - the unit of a column is red; give an item that isn't resolved back as it came - the last two are red.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed class VersionMigrationDefaultTextsTests
{
    private const int States = 40;

    private static readonly string[] PathsWithDefaults = ["S.NEW", "S.T#R1", "S.T.MORE", "S.T.STATE"];

    private enum NewTable
    {
        None,
        OfColumn,
        OfRow,
    }

    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private int _hidden;
    private FakePermitGroupResolver? _groups;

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
    [InlineData("en", "Flow: 1 → 2; State: Running → Stopped")]
    [InlineData("ru", "Расход: 1 → 2; Состояние: Работает → Остановлен")]
    public async Task Only_the_changed_columns_are_named_in_the_language_of_the_reader(string language, string expected)
    {
        var text = await TextAsync(
            language,
            new() { ["FLOW"] = "1", ["STATE"] = "RUN", ["NOTE"] = "same" },
            new() { ["FLOW"] = "2", ["STATE"] = "STOP", ["NOTE"] = "same" });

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

    /// <summary>Only the code of the column is new: the row still says no code.</summary>
    [Fact]
    public async Task A_column_with_a_new_code_and_the_same_value_is_not_the_stored_text()
        => Assert.Equal("Flow: 1 → 1", await TextAsync("en", new() { ["FLOW"] = "1" }, new() { ["FLOW_NEW"] = "1" }, targetFlow: "FLOW_NEW"));

    /// <summary>A registry the reader may not see: neither the name nor the code of an entry, and it is not read.</summary>
    [Fact]
    public async Task An_entry_of_a_hidden_registry_has_no_name_and_no_code()
    {
        _hidden = States;

        var text = await TextAsync("en", new() { ["FLOW"] = "1", ["STATE"] = "RUN" }, new() { ["FLOW"] = "2", ["STATE"] = "STOP" });

        Assert.Equal("Flow: 1 → 2; State: {noAccess} → {noAccess}", text);
        await _registries.DidNotReceive().FindEntriesByCodesAsync(
            Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The column takes the entries of a group, and a registry the reader may not see joined it on another node.</summary>
    [Fact]
    public async Task An_entry_of_a_group_with_a_hidden_registry_has_no_name_and_no_code()
    {
        _hidden = 41;
        var groups = new FakePermitGroupResolver().WithGroup(States, [42]);
        groups.OnEnsureFresh = () => groups.WithGroup(States, [41, 42]);
        _groups = groups;

        Assert.Equal("Flow: 1 → 2", await TextAsync("en", new() { ["FLOW"] = "1" }, new() { ["FLOW"] = "2" }));
        Assert.Equal(0, groups.EnsureFreshCalls);

        Assert.Equal("State: {noAccess} → {noAccess}", await TextAsync("en", new() { ["STATE"] = "RUN" }, new() { ["STATE"] = "STOP" }));
        Assert.Equal(1, groups.EnsureFreshCalls);
        await _registries.DidNotReceive().FindEntriesByCodesAsync(
            Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The default of a column: an entry by its name, a unit, which is kept as its id, by its symbol, and a text as it is.</summary>
    [Theory]
    [InlineData("en", false, "STATE: Running → Stopped", "MEASURE: % vol → 99", "NOTE:  → RUN", "MORE:  → Running")]
    [InlineData("ru", false, "STATE: Работает → Остановлен", "MEASURE: % об. → 99", "NOTE:  → RUN", "MORE:  → Работает")]
    [InlineData("en", true, "STATE: {noAccess} → {noAccess}", "MEASURE: % vol → 99", "NOTE:  → RUN", "MORE:  → {noAccess}")]
    public async Task The_default_of_a_column_is_said_for_a_person(
        string language, bool hidden, string state, string measure, string note, string more)
    {
        _hidden = hidden ? States : 0;
        var from = Version(1, 100, "FLOW", null, null, new() { ["STATE"] = "RUN", ["MEASURE"] = "11" });
        var to = Version(2, 200, "FLOW", null, null, new() { ["STATE"] = "STOP", ["MEASURE"] = "99", ["NOTE"] = "RUN", ["MORE"] = "RUN" });
        var plan = VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>());

        var items = await ResolveAsync(plan, from, to, language);

        Assert.Equal(
            new[] { state, measure, note, more }.Order(StringComparer.Ordinal),
            items.Where(i => i.Field == nameof(ColumnDef.DefaultValue))
                .Select(i => $"{i.Path["S.T.".Length..]}: {i.OldValue} → {i.NewValue}").Order(StringComparer.Ordinal));
        await _registries.Received(hidden ? 0 : 1).FindEntriesByCodesAsync(
            Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A value left under the code of a deleted column is shown in no cell, and its registry isn't known: it is not told.</summary>
    [Fact]
    public async Task A_code_no_registry_knows_stays_and_the_value_of_a_deleted_column_is_not_told()
        => Assert.Equal(
            "State: Running → LOST",
            await TextAsync("en", new() { ["STATE"] = "RUN", ["GONE"] = "x" }, new() { ["STATE"] = "LOST", ["LEFT"] = "y" }));

    /// <summary>A new table on a sheet both versions have shows the default of a column, or else that of a row.</summary>
    [Theory]
    [InlineData(false, false, "Running")]
    [InlineData(true, false, "Running")]
    [InlineData(false, true, "{noAccess}")]
    [InlineData(true, true, "{noAccess}")]
    public async Task The_default_of_a_new_table_is_said_for_a_person(bool ofRow, bool hidden, string expected)
    {
        _hidden = hidden ? States : 0;
        var from = Version(1, 100, "FLOW", null, null);
        var to = Version(2, 200, "FLOW", null, null, newTable: ofRow ? NewTable.OfRow : NewTable.OfColumn);
        var plan = VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>());
        Assert.Equal("RUN", Assert.Single(plan.Items, i => i.Path == "S.NEW").NewValue);

        var item = Assert.Single(await ResolveAsync(plan, from, to, "en"), i => i.Path == "S.NEW");

        Assert.Equal(("Added", nameof(ColumnDef.DefaultValue), null, expected), (item.Kind, item.Field, item.OldValue, item.NewValue));
    }

    /// <summary>Every way the planner says a default, all of a hidden registry: no item has a code of an entry.</summary>
    [Fact]
    public async Task No_item_of_the_planner_has_a_code_of_a_hidden_registry()
    {
        _hidden = States;
        var from = Version(1, 100, "FLOW", null, new() { ["STATE"] = "RUN", ["GONE"] = "RUN" }, new() { ["STATE"] = "RUN" });
        var to = Version(
            2, 200, "FLOW", null, new() { ["STATE"] = "STOP", ["MORE"] = "RUN", ["LEFT"] = "STOP" },
            new() { ["STATE"] = "STOP", ["MORE"] = "RUN" }, NewTable.OfColumn);
        var plan = VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>());
        Assert.Equal(
            PathsWithDefaults,
            plan.Items.Where(i => i.Field == nameof(ColumnDef.DefaultValue)).Select(i => i.Path).Order(StringComparer.Ordinal));

        var items = await ResolveAsync(plan, from, to, "en");

        Assert.Equal(plan.Items.Count, items.Count);
        Assert.All(items, i => Assert.False(HasCode(i.OldValue) || HasCode(i.NewValue), $"{i.Path}: {i.OldValue} → {i.NewValue}"));

        static bool HasCode(string? text)
            => text is not null && (text.Contains("RUN", StringComparison.Ordinal) || text.Contains("STOP", StringComparison.Ordinal));
    }

    /// <summary>A default at a place that isn't known here, whatever the kind of the item: said without a value, not as it is stored.</summary>
    [Theory]
    [InlineData("Added", "S.ELSEWHERE")]
    [InlineData("Added", "NEW_SHEET")]
    [InlineData("Added", "S.T#NEW_ROW")]
    [InlineData("DefaultValue", "S.T.ELSEWHERE")]
    [InlineData("DefaultValue", "S.T#ELSEWHERE")]
    [InlineData("DefaultValue", "HEADER")]
    [InlineData("Presentation", "S.T#ELSEWHERE")]
    [InlineData("Modified", "S.T.ELSEWHERE")]
    [InlineData("NotKnownYet", "")]
    public async Task A_default_that_is_not_resolved_is_never_told_as_it_is_stored(string kind, string path)
    {
        var from = Version(1, 100, "FLOW", null, null);
        var to = Version(2, 200, "FLOW", null, null);
        var plan = VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>()) with
        {
            Items = [new VersionMigrationItem(path, kind, ChangeClass.Safe, 0, nameof(ColumnDef.DefaultValue), "RAW1", "RAW2")],
        };

        var item = Assert.Single(await ResolveAsync(plan, from, to, "en"));

        Assert.Equal((path, kind), (item.Path, item.Kind));
        Assert.Null(item.Field);
        Assert.Null(item.OldValue);
        Assert.Null(item.NewValue);
    }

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
            : [new VersionMigrationTableRename("T", "T", "S", [new VersionMigrationColumnRename("FLOW", targetFlow)])];
        var plan = VersionMigrationPlanner.Plan(from, to, [], new Dictionary<int, long>(), renames);

        var items = await ResolveAsync(plan, from, to, language);

        Assert.Equal(plan.Items.Count, items.Count);
        var item = Assert.Single(items, i => i.Path == "S.T#R1");
        Assert.Equal((VersionMigrationDefaultTexts.RowDefaultsField, null), (item.Field, item.OldValue));
        return item.NewValue;
    }

    private Task<IReadOnlyList<VersionMigrationItem>> ResolveAsync(
        VersionMigrationPlan plan, TemplateVersionSnapshot from, TemplateVersionSnapshot to, string language)
        => VersionMigrationDefaultTexts.ResolveAsync(
            plan.Items, from, to, plan, _units, _registries, _groups, id => id == _hidden, language, CancellationToken.None);

    private static TemplateVersionSnapshot Version(
        int id, int firstId, string flow, string? flowDefault, Dictionary<string, string>? defaults, Dictionary<string, string>? ofColumns = null,
        NewTable newTable = NewTable.None)
    {
        var builder = new TemplateBuilder { TemplateVersionId = id, NextId = firstId };
        var sheet = builder.Sheet("S");
        var table = builder.Table(sheet, "T", layout: TableLayoutKind.PerPeriodInstance);
        Named(builder.Column(table, flow), "Flow", "Расход").SetPresentation(flowDefault, displayFormat: null, styleId: null);
        Named(builder.Column(table, "STATE", CellDataType.Lookup), "State", "Состояние").SetLookup(States);
        Named(builder.Column(table, "NOTE", CellDataType.String), "Note", "Примечание");
        Named(builder.Column(table, "MEASURE", CellDataType.Unit), "Measure", "Единица");
        foreach (var i in Enumerable.Range(1, 7))
        {
            builder.Column(table, $"X{i}", CellDataType.String);
        }

        if (ofColumns?.ContainsKey("MORE") == true)
        {
            Named(builder.Column(table, "MORE", CellDataType.Lookup), "More", "Ещё").SetLookup(States);
        }

        foreach (var column in table.Columns.Where(c => ofColumns?.ContainsKey(c.Code) == true))
        {
            column.SetPresentation(ofColumns![column.Code], displayFormat: null, styleId: null);
        }

        builder.Row(table, "R1").SetCellDefaults(defaults);
        if (newTable != NewTable.None)
        {
            var added = builder.Table(sheet, "NEW", layout: TableLayoutKind.PerPeriodInstance);
            builder.Column(added, "NUMBER");
            var state = builder.Column(added, "KIND", CellDataType.Lookup);
            state.SetLookup(States);
            state.SetPresentation(newTable == NewTable.OfColumn ? "RUN" : null, displayFormat: null, styleId: null);
            builder.Row(added, "N1").SetCellDefaults(newTable == NewTable.OfRow ? new Dictionary<string, string> { ["KIND"] = "RUN" } : null);
        }

        return builder.Build();
    }

    private static ColumnDef Named(ColumnDef column, string en, string ru)
    {
        typeof(ColumnDef).GetProperty(nameof(ColumnDef.HeaderL10n))!.SetValue(column, Name(en, ru));
        return column;
    }

    private static LocalizedText Name(string en, string ru) => new(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru });
}
