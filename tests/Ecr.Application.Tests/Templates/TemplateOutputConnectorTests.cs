// tests/Ecr.Application.Tests/Templates/TemplateOutputConnectorTests.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// fx-publish-connects-columns: when a result column is connected and why it is not. The codes are made up in each test: the rule comes
/// from the script and the template only.
/// </summary>
public sealed class TemplateOutputConnectorTests
{
    private const int VersionId = 70;

    private readonly ITemplateConnectionStore _store = Substitute.For<ITemplateConnectionStore>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly List<UnconnectedColumn> _columns = [];
    private readonly List<LiveTable> _tables = [];
    private readonly List<MethodologyVersionInfo> _versions = [];
    private readonly Dictionary<int, MethodologyScript> _texts = [];
    private readonly List<EarlierColumnBinding> _earlier = [];
    private IDependencyGraphProvider? _graph;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task One_result_connects_and_the_name_of_the_column_alone_does_not()
    {
        Column(1, "KG");
        Column(2, "LOST");
        Script(5, "rows from T1;\noutput KG : t = row.V * 2;");
        Script(6, "rows from OTHER;\noutput LOST : t = row.V * 2;");

        Assert.Equal([null, UnconnectedReason.NoResult], await ReasonsAsync());
    }

    /// <summary>The version in force and the ones published for a later day; an older one says nothing any more.</summary>
    [Theory]
    [InlineData("OLD", UnconnectedReason.NoResult)]
    [InlineData("NOW", null)]
    [InlineData("LATER", null)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Versions_in_force_or_later_decide(string column, UnconnectedReason? expected)
    {
        Column(1, column);
        Script(5, "rows from T1;\noutput OLD : t = row.V;", versionId: 51, from: new DateOnly(2025, 1, 1));
        Script(5, "rows from T1;\noutput NOW : t = row.V;", versionId: 52, from: new DateOnly(2026, 1, 1));
        Script(5, "rows from T1;\noutput LATER : t = row.V;", versionId: 53, from: new DateOnly(2027, 1, 1));

        Assert.Equal([expected], await ReasonsAsync());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Two_outputs_of_one_methodology_are_a_doubt_too()
    {
        // The template links the month column to both names.
        Column(1, "JAN", month: 1, holds: ["KG", "TN"]);
        Script(5, "rows from T1;\noutput KG : t = row.V;\noutput TN : t = row.V * 2;");

        Assert.Equal([UnconnectedReason.SeveralResults], await ReasonsAsync());
    }

    [Theory]
    [InlineData(true, "{}", 5, null)]
    [InlineData(false, "{}", 5, UnconnectedReason.ChangedByPerson)]
    [InlineData(true, "{\"9\":\"gas\"}", 5, UnconnectedReason.ChangedByPerson)]
    [InlineData(true, "{}", 8, UnconnectedReason.ChangedByPerson)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task The_last_binding_of_an_earlier_version_is_the_choice_of_a_person(
        bool active, string condition, int methodologyId, UnconnectedReason? expected)
    {
        Column(1, "KG");
        Script(5, "rows from T1;\noutput KG : t = row.V;");
        _earlier.Add(new EarlierColumnBinding(1, 60, 5, "KG", "{\"3\":\"older\"}", true));
        _earlier.Add(new EarlierColumnBinding(1, 65, methodologyId, "KG", condition, active));

        Assert.Equal([expected], await ReasonsAsync());
    }

    /// <summary>The earlier version showed another result: only a new name in the template says that the column is to change it.</summary>
    [Theory]
    [InlineData(true, "{}", true, null)]
    [InlineData(true, "{\"9\":\"gas\"}", true, null)]
    [InlineData(true, "{}", false, UnconnectedReason.ChangedByPerson)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_binding_to_another_result_gives_way_to_a_later_choice(
        bool active, string condition, bool renamed, UnconnectedReason? expected)
    {
        Column(1, "KG");
        Script(5, "rows from T1;\noutput KG : t = row.V;");
        _earlier.Add(new EarlierColumnBinding(1, 65, 5, "TN", condition, active, renamed));

        Assert.Equal([expected], await ReasonsAsync());
    }

    /// <summary>D-474: such a binding is refused by the publication, so the publication must not make it.</summary>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, null, UnconnectedReason.YearColumn)]
    [InlineData(TemplateLayout.YearWithMonthColumns, 3, null)]
    [InlineData(TemplateLayout.PerMonthCopies, null, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_column_with_one_value_for_the_year_takes_no_result_of_a_month(
        TemplateLayout layout, int? month, UnconnectedReason? expected)
    {
        Column(1, "KG", month, month is null ? null : ["KG"], layout: layout);
        Script(5, "rows from T1;\noutput KG : t = row.V;");

        Assert.Equal([expected], await ReasonsAsync());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Only_the_first_table_of_a_code_is_calculated()
    {
        Column(1, "KG", repeated: true);
        Script(5, "rows from T1;\noutput KG : t = row.V;");

        Assert.Equal([UnconnectedReason.NoResult], await ReasonsAsync());
    }

    /// <summary>Methodology 5 already reads what template 7 gives; its first binding to template 7 would close the circle.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_connection_that_closes_a_cycle_is_left()
    {
        Column(1, "KG");
        Script(5, "rows from T1;\noutput KG : t = row.V;");
        var edge = new DependencyEdge(
            new DependencyNodeRef(DependencyNodeKind.Template, 7), new DependencyNodeRef(DependencyNodeKind.Methodology, 5),
            DependencyEdgeKind.DocumentReference, PeriodScope.All, []);
        _graph = Substitute.For<IDependencyGraphProvider>();
        _graph.GetAsync(Arg.Any<CancellationToken>()).Returns(new DependencyGraphSnapshot("1", [], [edge], [], [], [], []));

        Assert.Equal([UnconnectedReason.Cycle], await ReasonsAsync());
    }

    /// <summary>The page says "and N more" by the lines it got: a line the server kept back would be missing from that number.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void The_answer_has_a_line_for_every_table_and_counts_the_columns_it_does_not_name()
    {
        var plan = new TemplateConnectionPlan(
            VersionId,
            [
                .. from table in Enumerable.Range(1, 60)
                   from column in Enumerable.Range(1, 7)
                   select new ColumnConnection(
                       new UnconnectedColumn(
                           7, "TPL", TemplateLayout.PerMonthCopies, Name("Sheet"), table, $"T{table}", Name($"Table {table}"),
                           TableLayoutKind.PerPeriodInstance, false, (table * 10) + column, Name($"Column {column}"), false, false),
                       [], UnconnectedReason.NoResult),
            ],
            []);

        var answer = plan.ToDto([]);

        Assert.Equal((60, 420), (answer.Left.Count, answer.LeftColumns));
        Assert.All(answer.Left, line => Assert.Equal((5, 7), (line.ColumnNamesL10n.Count, line.Columns)));
    }

    /// <summary>A result in kg: a column in t takes it, one in m3 does not, and one without a unit is not compared.</summary>
    [Theory]
    [InlineData(2, null)]
    [InlineData(3, UnconnectedReason.OtherUnit)]
    [InlineData(null, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_column_in_a_unit_of_another_dimension_is_not_connected(int? columnUnitId, UnconnectedReason? expected)
    {
        Column(1, "OUT_A", unitId: columnUnitId);
        Script(5, "rows from T1;\noutput OUT_A: kg = 1;");

        Assert.Equal([expected], await ReasonsAsync());
    }

    /// <summary>One number is stored for a row and a result: columns of a table in kg and in t cannot both show it, so neither is connected.</summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(null, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Columns_of_a_table_in_different_units_do_not_take_one_result(int? secondUnitId, bool areConnected)
    {
        Column(1, "OUT_A", unitId: 1);
        Column(2, "OUT_A_M02", month: 2, unitId: secondUnitId);
        Script(5, "rows from T1;\noutput OUT_A: kg = 1;");

        var reasons = await ReasonsAsync();

        Assert.Equal(2, reasons.Length);
        Assert.All(reasons, reason => Assert.Equal(areConnected ? (UnconnectedReason?)null : UnconnectedReason.SeveralUnits, reason));
    }

    private static IUnitCatalog Units()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
            {
                ["kg"] = new(1, "kg", 1, DimensionCode: "Mass"),
                ["t"] = new(2, "t", 1, 1000m, DimensionCode: "Mass"),
                ["m3"] = new(3, "m3", 2, DimensionCode: "Volume"),
            },
            new Dictionary<string, int>(StringComparer.Ordinal)));
        return units;
    }

    private async Task<UnconnectedReason?[]> ReasonsAsync()
    {
        _store.ListUnconnectedColumnsAsync(VersionId, Arg.Any<CancellationToken>()).Returns(_columns);
        _store.ListTablesAsync(Arg.Any<IReadOnlyList<UnconnectedColumn>>(), VersionId, Arg.Any<CancellationToken>()).Returns(_tables);
        _store.ListMethodologyVersionsAsync(Arg.Any<CancellationToken>()).Returns(_versions);
        _store.ListEarlierBindingsAsync(VersionId, Arg.Any<CancellationToken>()).Returns(_earlier);
        _methodologies.GetScriptsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(_texts);
        _methodologies.FindLiveTablesByCodesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        var connector = new TemplateOutputConnector(
            _store, Substitute.For<ICalculationBindingStore>(), _methodologies, MonthColumnCodes.Default,
            new TestClock(new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)), _graph, units: Units());

        var plan = await connector.PlanAsync(VersionId, CancellationToken.None);
        return [.. plan.Columns.Select(c => c.Reason)];
    }

    private void Column(
        int id, string code, int? month = null, string[]? holds = null, bool repeated = false,
        TemplateLayout layout = TemplateLayout.PerMonthCopies, int? unitId = null)
    {
        _columns.Add(new UnconnectedColumn(
            7, "TPL", layout, Name("Sheet"), 100, "T1", Name("Table"), TableLayoutKind.PerPeriodInstance, repeated, id, Name(code),
            month is not null, HasSwitchedOffBinding: false));
        var table = _tables.SingleOrDefault() ?? new LiveTable(7, "TPL", VersionId, 100, "T1", [], []);
        _tables.Clear();
        _tables.Add(table with
        {
            Columns = [.. table.Columns, new LiveColumn(id, code, CellDataType.Calculated, month is not null, (byte?)month, unitId)],
            MonthLinks = [.. table.MonthLinks, .. (holds ?? []).Select(name => new MonthLink(name, month!.Value, id))],
        });
    }

    private void Script(int methodologyId, string text, int? versionId = null, DateOnly? from = null)
    {
        var id = versionId ?? methodologyId * 10;
        _versions.Add(new MethodologyVersionInfo(
            methodologyId, $"M{methodologyId}", Name("Methodology"), id, "1.0", from ?? new DateOnly(2026, 1, 1),
            TemplateVersionStatus.Published, MethodologyEngine.Script, CalculationLevel.Configuration));
        _texts[id] = new MethodologyScript(text, null, MethodologyEngine.Script, IsLibrary: false, NumericMode.Strict);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
