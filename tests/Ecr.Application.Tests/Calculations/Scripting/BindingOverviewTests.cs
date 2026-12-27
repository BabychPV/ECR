// tests/Ecr.Application.Tests/Calculations/Scripting/BindingOverviewTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.Scripting;

/// <summary>
/// ms-bindings-summary: the methodology page shows in numbers what the program connected by itself and as lines only what differs.
/// </summary>
public sealed class BindingOverviewTests
{
    private const int MethodologyId = 5;
    private const int Old = 9;
    private const int Current = 10;

    private const string Text =
        "rows from T1, T2;\nvar h = row.Hours;\noutput OUT_A : t = h;\noutput OUT_B : kg = h;";

    private readonly ICalculationBindingStore _bindings = Substitute.For<ICalculationBindingStore>();
    private readonly IMethodologyDraftStore _drafts = Substitute.For<IMethodologyDraftStore>();
    private readonly IMethodologyStore _store = ScriptTestKit.Store();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly TestClock _clock = new(new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc));
    private readonly Methodology _methodology = ScriptTestKit.NewMethodology("M_ONE", MethodologyId);
    private readonly List<BindingFact> _facts = [];
    private readonly List<BoundTable> _tables = [];
    private readonly List<LiveTable> _live = [];

    public BindingOverviewTests()
    {
        _user.UserId.Returns(9);
        Allow(GetBindingSummaryHandler.Permission);
        _drafts.FindAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns(_methodology);
        _bindings.ListBindingFactsAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns(_ => _facts);
        _bindings.ListBoundTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => _tables.Where(t => call.Arg<IReadOnlyCollection<int>>().Contains(t.TableDefId)).ToList());
        _bindings.ListOutputMonthLinksAsync(
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => _live
                .Where(t => call.Arg<IReadOnlyCollection<int>>().Contains(t.TableDefId))
                .SelectMany(t => t.MonthLinks
                    .Where(l => call.Arg<IReadOnlyCollection<string>>().Contains(l.Name, StringComparer.OrdinalIgnoreCase)
                                || t.Columns.Any(c => c.Id == l.ColumnDefId && c.DataType == CellDataType.Calculated))
                    .Select(l => new TableMonthLink(t.TableDefId, l)))
                .ToList());
        _bindings.ListCurrentTemplateVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>().Select(id => Version(Current, id)).ToList());
        _store.FindLiveTablesByCodesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => _live
                .Where(t => call.Arg<IReadOnlyCollection<string>>().Contains(t.TableCode, StringComparer.OrdinalIgnoreCase))
                .ToList());
    }

    /// <summary>
    /// The rule of the page is the rule of the publication: whatever the publication adds is automatic, and after it nothing is left
    /// to connect. Yearly columns in one table, month columns in the other.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-R")]
    public async Task What_the_publication_adds_is_automatic_and_nothing_else_is_left_to_connect()
    {
        Script(Text);
        AddLive(100, "T1", Column(1, "OUT_A"), Column(2, "OUT_B"), Column(3, "OUT_X"));
        AddLive(200, "T2", Column(4, "OUT_A_M01", 1), Column(5, "out_a_m02", 2), Column(6, "OUT_B_M01", 1));
        var before = await SummaryAsync();

        Assert.Equal(
            [(BindingState.NotConnected, 4)],
            Assert.Single(before.TemplateVersions).Issues.GroupBy(i => i.State).Select(g => (g.Key, g.Sum(i => i.Counts.Pairs))));

        await PublishAsync();
        var version = Assert.Single((await SummaryAsync()).TemplateVersions);

        Assert.Equal(5, _facts.Count);
        Assert.Equal(new BindingCountsDto(Tables: 2, Outputs: 2, Pairs: 4, Columns: 5), version.Automatic);
        Assert.Empty(version.Issues);
        Assert.True(version.IsCurrent);
    }

    /// <summary>
    /// ms-bindings-month-metadata: the month columns of an output have codes of another scheme, the template links them to the output.
    /// The publication connects exactly the linked columns and the page calls them automatic; a link to an input connects nothing.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    [InlineData(12)]
    [InlineData(11)]
    public async Task Linked_month_columns_are_connected_whatever_their_codes(int linked)
    {
        Script(Text);
        AddLive(100, "T1",
        [
            .. Enumerable.Range(1, 12).Select(m => Column(m, $"MONTH{m}_CO2", (byte)m)),
            new LiveColumn(20, "MONTH1_IN", CellDataType.Decimal, true, 1, null),
        ]);
        _live[0] = _live[0] with
        {
            MonthLinks =
            [
                .. Enumerable.Range(1, linked).Select(m => new MonthLink("OUT_A", (byte)m, m)),
                new MonthLink("OUT_B", 1, 20),
            ],
        };

        await PublishAsync();
        var version = Assert.Single((await SummaryAsync()).TemplateVersions);

        Assert.Equal(Enumerable.Range(1, linked), _facts.Select(f => f.ColumnDefId));
        Assert.All(_facts, f => Assert.Equal("OUT_A", f.OutputCode));
        Assert.Equal(new BindingCountsDto(Tables: 1, Outputs: 1, Pairs: 1, Columns: linked), version.Automatic);
        Assert.Contains(version.Issues, i => i.State == BindingState.OutputWithoutColumn && i.OutputCodes[0] == "OUT_B");

        // Eleven links of twelve: a result is shown nowhere for a month, and the page says for which one.
        (string, int)[] unlinked = linked == 12 ? [] : [("OUT_A", 12)];
        Assert.Equal(
            unlinked,
            version.Issues.Where(i => i.State == BindingState.MonthNotLinked)
                .SelectMany(i => i.OutputCodes.SelectMany(o => i.Months.Select(m => (o, m)))));
    }

    /// <summary>
    /// M1: a column that the template links to an output belongs to it alone. Its code may still look like a month of another output,
    /// and that output stands first in the script.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    public async Task A_column_linked_to_another_output_is_not_taken_by_name()
    {
        Script(Text);
        AddLive(100, "T1", Column(5, "OUT_A_M05", 5), Column(6, "OUT_A_M06", 6));
        _live[0] = _live[0] with { MonthLinks = [new MonthLink("OUT_B", 5, 5)] };

        await PublishAsync();

        Assert.Equal([(5, "OUT_B"), (6, "OUT_A")], _facts.Select(f => (f.ColumnDefId, f.OutputCode)).Order());
        Assert.Equal(2, Assert.Single((await SummaryAsync()).TemplateVersions).Automatic.Columns);
    }

    /// <summary>
    /// M2: a partly linked output is not completed by names, in the publication as in the calculation: the usual code of month 12 is
    /// not connected, and the page does not offer it to the next publication.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    public async Task A_partly_linked_output_names_its_unlinked_month()
    {
        Script("rows from T1;\nvar h = row.Hours;\noutput OUT_A : t = h;");
        AddLive(100, "T1", [.. Enumerable.Range(1, 12).Select(m => Column(m, $"OUT_A_M{m:00}", (byte)m))]);
        _live[0] = _live[0] with
        {
            MonthLinks = [.. Enumerable.Range(1, 11).Select(m => new MonthLink("OUT_A", (byte)m, m))],
        };

        await PublishAsync();

        Assert.Equal(Enumerable.Range(1, 11), _facts.Where(f => f.OutputCode == "OUT_A").Select(f => f.ColumnDefId));
        var issue = Assert.Single(Assert.Single((await SummaryAsync()).TemplateVersions).Issues);
        Assert.Equal((BindingState.MonthNotLinked, "OUT_A", 12), (issue.State, Assert.Single(issue.OutputCodes), Assert.Single(issue.Months)));
    }

    /// <summary>
    /// ⛔ A name proves nothing: a table the script does not name has columns with the codes of its outputs. They are not
    /// "not connected", and a binding to one of them is not automatic.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-R")]
    public async Task The_table_of_the_script_counts_and_not_only_the_name_of_the_column()
    {
        Script("rows from TPL.T1;\nvar h = row.Hours;\noutput OUT_A : t = h;");
        AddLive(100, "T1", Column(1, "OUT_A"));
        AddLive(200, "T_OTHER", Column(2, "OUT_A"));
        AddLive(300, "T1", 2, "TPL2", Column(3, "OUT_A"));
        Bind(100, 1, "OUT_A");
        Bind(200, 2, "OUT_A");

        var version = Assert.Single((await SummaryAsync()).TemplateVersions);

        Assert.Equal(new BindingCountsDto(1, 1, 1, 1), version.Automatic);
        var issue = Assert.Single(version.Issues);
        Assert.Equal((BindingState.OtherTable, "T_OTHER"), (issue.State, Assert.Single(issue.TableCodes)));
    }

    /// <summary>AC-1: each kind has its own name; the first one that applies wins.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-1")]
    public async Task Every_exception_is_named()
    {
        Script(Text + "\noutput OUT_NONE : kg = h;");
        AddLive(
            100, "T1",
            Column(1, "OUT_A"), Column(2, "OUT_B"), Column(3, "RESULT"),
            new LiveColumn(4, "TOTAL", CellDataType.Formula, false, null, null));
        Bind(100, 1, "OUT_A", match: """{"KIND":"x"}""");
        Bind(100, 2, "OUT_B", active: false);
        Bind(100, 3, "OUT_B");
        Bind(100, 4, "OUT_B");
        Bind(100, 1, "OUT_GONE");
        Bind(100, 90, "OUT_B", deleted: true);

        var version = Assert.Single((await SummaryAsync()).TemplateVersions);

        Assert.Equal(new BindingCountsDto(0, 0, 0, 0), version.Automatic);
        Assert.Equal(
            [
                (BindingState.ColumnDeleted, "OUT_B", 1),
                (BindingState.OutputMissing, "OUT_GONE", 1),
                (BindingState.OutputWithoutColumn, "OUT_NONE", 0),
                (BindingState.SwitchedOff, "OUT_B", 1),
                (BindingState.Condition, "OUT_A", 1),
                (BindingState.FormulaColumn, "OUT_B", 1),
                (BindingState.OtherName, "OUT_B", 1),
            ],
            version.Issues.Select(i => (i.State, Assert.Single(i.OutputCodes), i.Counts.Columns)));
    }

    /// <summary>
    /// OUT_A is in t: with a column in kg nothing is wrong, the number is converted. With a column in m3 the page says so, and the publication does not
    /// connect such a pair by itself.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task A_result_and_a_column_of_other_dimensions_are_named_and_not_connected()
    {
        Script(Text);
        AddLive(100, "T1", Column(1, "OUT_A") with { UnitId = ScriptTestKit.Kg });
        AddLive(200, "T2", Column(2, "OUT_A") with { UnitId = ScriptTestKit.CubicMetre });
        Bind(100, 1, "OUT_A");
        Bind(200, 2, "OUT_A");

        var version = Assert.Single((await SummaryAsync()).TemplateVersions);

        Assert.Equal(1, version.Automatic.Columns);
        Assert.Equal(["T2"], Assert.Single(version.Issues, i => i.State == BindingState.OtherUnit).TableCodes);

        _facts.Clear();
        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(() => PublishAsync());
        Assert.Equal("err.ECR-CALC-0422.outputUnitOfOtherDimension", refusal.Details!["messageKey"]);
        Assert.Equal("T2", refusal.Details["table"]);
        Assert.Equal("1." + Current, refusal.Details["version"]);
        Assert.Equal([1], _facts.Select(f => f.ColumnDefId));
    }

    /// <summary>
    /// OUT_A goes to a column in kg and to one in t of the same table: only one number is stored, so one of them would be wrong. The publication refuses
    /// to connect the second one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task A_second_column_in_another_unit_of_the_same_table_is_not_connected()
    {
        Script(Text);
        AddLive(
            100, "T1", Column(1, "OUT_A") with { UnitId = ScriptTestKit.Kg }, Column(2, "OUT_A_M02", 2) with { UnitId = ScriptTestKit.Tonne });

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(() => PublishAsync());

        Assert.Equal("err.ECR-CALC-0422.outputColumnsOfTwoUnits", refusal.Details!["messageKey"]);
        Assert.Equal([1], _facts.Select(f => f.ColumnDefId));

        // A pair from before the check: the page names it.
        Bind(100, 2, "OUT_A");
        var version = Assert.Single((await SummaryAsync()).TemplateVersions);
        Assert.Equal(2, Assert.Single(version.Issues, i => i.State == BindingState.SeveralUnits).Counts.Columns);
    }

    /// <summary>
    /// The version published before gave the same result to the same tables, and the columns stand in a published template that nobody can change: the next
    /// publication goes through, connects what fits and names the rest. A result or a table that is new in this version is still refused.
    /// </summary>
    [Theory]
    [InlineData("OUT_A", ScriptTestKit.Tonne, "T1, T2", true)]
    [InlineData("OUT_A", ScriptTestKit.Gram, "T1, T2", false)]
    [InlineData("OUT_B", ScriptTestKit.Tonne, "T1, T2", false)]
    [InlineData("OUT_A", ScriptTestKit.Tonne, "T1", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task A_pair_from_before_does_not_stop_the_next_publication(string output, int unitId, string tables, bool isOld)
    {
        AddLive(100, "T1", Column(1, "OUT_A") with { UnitId = ScriptTestKit.Kg }, Column(3, "OUT_A_M02", 2) with { UnitId = ScriptTestKit.Tonne });
        AddLive(200, "T2", Column(2, "OUT_A") with { UnitId = ScriptTestKit.CubicMetre });
        var before = ScriptTestKit.WithId(
            new MethodologyVersion(MethodologyId, "0.9", CalculationLevel.Configuration, 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), MethodologyEngine.Script),
            40);
        _store.GetPublishedVersionsAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns(new List<MethodologyVersion> { before });
        _store.GetOutputsAsync(40, Arg.Any<CancellationToken>()).Returns(new List<MethodologyOutput> { new(40, EcrCode.Create(output), unitId) });
        _store.GetScriptAsync(40, Arg.Any<CancellationToken>()).Returns(
            new MethodologyScript($"rows from {tables};\noutput OUT_A : t = row.Hours;", null, MethodologyEngine.Script, false, NumericMode.Strict));

        if (!isOld)
        {
            await Assert.ThrowsAsync<BusinessRuleException>(() => PublishAsync());
            return;
        }

        var published = await PublishAsync();
        Assert.Equal([1], _facts.Select(f => f.ColumnDefId));
        Assert.Equal([("T1", "OUT_A_M02"), ("T2", "OUT_A")], published.LeftForUnit.Select(c => (c.TableCode, c.ColumnCode)));
        Assert.Equal(
            "Output OUT_A (t) is not connected to column T2.OUT_A of template version 1.10: the column shows m3, and the number would be wrong there. "
            + "It was so before this publication, too. Set a matching unit in a new template version, or add an output in m3 to the methodology.",
            OutputColumnUnits.Warning(null, published.LeftForUnit[1]));
    }

    /// <summary>
    /// E17: a column kept once for the year takes no result of a month, so a publication does not connect it by its name. It names the column, and the
    /// page does not promise it. A binding of such a column from before stays, and nobody speaks of it again.
    /// </summary>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInColumns, false, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, TableLayoutKind.PerPeriodInstance, false, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInRows, false, true)]
    [InlineData(TemplateLayout.PerMonthCopies, TableLayoutKind.MonthsInColumns, false, true)]
    [InlineData(TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInColumns, true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "E17")]
    public async Task A_column_kept_once_for_the_year_is_not_connected_by_its_name(
        TemplateLayout layout, TableLayoutKind kind, bool boundBefore, bool takes)
    {
        Script("rows from T1;\noutput OUT_A : t = row.Hours;");
        AddLive(100, "T1", Column(1, "OUT_A"), Column(2, "OUT_A_M02", 2));
        _live[0] = _live[0] with { Layout = layout, LayoutKind = kind };
        var before = new List<CalculationBinding>();
        if (boundBefore)
        {
            Bind(100, 1, "OUT_A");
            before.Add(new CalculationBinding(100, 1, MethodologyId, "OUT_A", "{}"));
        }

        var published = await PublishAsync(before);

        Assert.Equal(takes ? [1, 2] : [2], _facts.Select(f => f.ColumnDefId).Order());
        Assert.Equal(["OUT_A"], published.BoundOutputCodes);
        Assert.Equal(takes ? [] : [new ColumnLeftForYear("OUT_A", "T1", "OUT_A", "1." + Current)], published.LeftForYear);
        Assert.DoesNotContain(Assert.Single((await SummaryAsync()).TemplateVersions).Issues, i => i.State == BindingState.NotConnected);
    }

    /// <summary>The same problem in several tables is one line; another set of outputs is another line.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-1")]
    public async Task Equal_problems_of_several_tables_are_one_line()
    {
        Script("rows from T1, T2, T3;\nvar h = row.Hours;\noutput OUT_A : t = h;\noutput OUT_B : kg = h;");
        AddLive(100, "T1");
        AddLive(200, "T2");
        AddLive(300, "T3", Column(1, "OUT_A"));
        Bind(300, 1, "OUT_A");

        var issues = Assert.Single((await SummaryAsync()).TemplateVersions).Issues;

        Assert.All(issues, i => Assert.Equal(BindingState.OutputWithoutColumn, i.State));
        Assert.Equal(["T1,T2: OUT_A,OUT_B", "T3: OUT_B"], issues.Select(i => string.Join(',', i.TableCodes) + ": " + string.Join(',', i.OutputCodes)));
        Assert.Equal(new BindingCountsDto(2, 2, 4, 0), issues[0].Counts);
    }

    /// <summary>
    /// A removed column of an old template version belongs to that version. What is not connected is asked only of the current one:
    /// nobody can add a column to a published version.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-U")]
    public async Task The_current_template_version_comes_first_and_keeps_its_own_problems()
    {
        Script("rows from T1;\nvar h = row.Hours;\noutput OUT_A : t = h;");
        _tables.Add(new BoundTable(50, "T1", Name("T1"), false, Version(Old, 1, TemplateVersionStatus.Deprecated)));
        Bind(50, 80, "OUT_A", deleted: true);
        AddLive(100, "T1", Column(1, "OUT_A"));
        Bind(100, 1, "OUT_A");

        var versions = (await SummaryAsync()).TemplateVersions;

        Assert.Equal([(Current, true, 0), (Old, false, 1)], versions.Select(v => (v.TemplateVersionId, v.IsCurrent, v.Issues.Count)));
        Assert.Equal(BindingState.ColumnDeleted, versions[1].Issues[0].State);
    }

    /// <summary>A script without tables runs where a person has bound it: the bindings are by hand, an output shown nowhere is named.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-U")]
    public async Task A_script_without_tables_has_only_bindings_by_hand()
    {
        Script("output OUT_A : t = 1;\noutput OUT_B : kg = 2;", CalculationLevel.Module);
        AddLive(100, "T1", Column(1, "RESULT"));
        Bind(100, 1, "OUT_A");

        var issues = Assert.Single((await SummaryAsync()).TemplateVersions).Issues;

        Assert.Equal([BindingState.OutputWithoutColumn, BindingState.OtherTable], issues.Select(i => i.State));
        Assert.Empty(issues[0].TableCodes);
        Assert.Equal("OUT_B", Assert.Single(issues[0].OutputCodes));
    }

    /// <summary>The script in force today counts, not a newer draft.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-R")]
    public async Task The_script_in_force_is_compared()
    {
        var published = Script("rows from T1;\nvar h = row.Hours;\noutput OUT_A : t = h;");
        _methodology.PublishVersion(published, 1, "first", new DateOnly(2026, 1, 1), testsPassed: true, _clock.UtcNow);
        Script("rows from T1;\nvar h = row.Hours;\noutput OUT_NEW : t = h;", number: "2.0", id: 51);
        AddLive(100, "T1", Column(1, "OUT_A"));
        Bind(100, 1, "OUT_A");

        var summary = await SummaryAsync();

        Assert.Equal("1.0", summary.ScriptVersion);
        Assert.Equal(1, summary.TemplateVersions[0].Automatic.Columns);
    }

    /// <summary>No bindings and no script: an empty answer without problems; no script: nothing is called automatic.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-U")]
    public async Task Without_a_script_nothing_is_called_automatic()
    {
        var empty = await SummaryAsync();
        Assert.Null(empty.ScriptVersion);
        Assert.Equal(0, empty.Total);
        Assert.Empty(empty.TemplateVersions);

        AddLive(100, "T1", Column(1, "OUT_A"));
        Bind(100, 1, "OUT_A");
        var version = Assert.Single((await SummaryAsync()).TemplateVersions);

        Assert.Equal(0, version.Automatic.Columns);
        Assert.Equal(BindingState.NotCompared, Assert.Single(version.Issues).State);
    }

    /// <summary>The summary stays short: names are cut, counts are not.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-P")]
    public async Task The_summary_names_only_the_first_codes()
    {
        var many = BindingOverview.MaxNames + 5;
        Script("rows from T1;\nvar h = row.Hours;\n"
               + string.Join('\n', Enumerable.Range(10, many).Select(i => $"output OUT_{i} : t = h;")));
        AddLive(100, "T1");

        var issue = Assert.Single(Assert.Single((await SummaryAsync()).TemplateVersions).Issues);

        Assert.Equal(BindingOverview.MaxNames, issue.OutputCodes.Count);
        Assert.Equal(many, issue.Counts.Outputs);
    }

    /// <summary>AC-2: pages without gaps or repeats, the search over all bindings, the kind and the template version.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-2")]
    public async Task The_full_list_comes_in_pages_and_is_searched_whole()
    {
        Script("rows from T1;\nvar h = row.Hours;\noutput OUT_A : t = h;");
        _tables.Add(new BoundTable(50, "T1", Name("T1"), false, Version(Old, 1, TemplateVersionStatus.Deprecated)));
        AddLive(100, "T1", [.. Enumerable.Range(1, 5).Select(i => Column(i, $"C_{i}"))]);
        Bind(50, 80, "OUT_A");
        for (var i = 1; i <= 5; i++)
        {
            Bind(100, i, "OUT_A");
        }

        var first = await ListAsync(new BindingListFilter(), new CursorRequest(4));
        var second = await ListAsync(new BindingListFilter(), new CursorRequest(4, first.NextCursor));

        Assert.Equal([1, 2, 3, 4, 5, 80], first.Items.Concat(second.Items).Select(r => r.Binding.ColumnDefId));
        Assert.Equal(6, first.TotalCount);
        Assert.Equal(6, second.TotalCount);
        Assert.Null(second.NextCursor);
        Assert.Equal([true, false], second.Items.Select(r => r.IsCurrentVersion));

        Assert.Equal(5, Assert.Single((await ListAsync(new BindingListFilter(" c_5 "), new CursorRequest(1))).Items).Binding.ColumnDefId);
        Assert.Equal(80, Assert.Single((await ListAsync(new BindingListFilter(TemplateVersionId: Old), new CursorRequest())).Items).Binding.ColumnDefId);
        Assert.Empty((await ListAsync(new BindingListFilter(State: "SwitchedOff"), new CursorRequest())).Items);
        Assert.Equal(6, (await ListAsync(new BindingListFilter(State: "OtherName"), new CursorRequest())).TotalCount);
    }

    [Theory]
    [InlineData("NoSuchKind", null)]
    [InlineData("3", null)]
    [InlineData(null, "x")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-2")]
    public async Task A_wrong_kind_or_cursor_is_refused_and_not_ignored(string? state, string? cursor)
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => ListAsync(new BindingListFilter(State: state), new CursorRequest(10, cursor)));

        Assert.Equal("err.ECR-REQ-0422.bindingListInvalid", error.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-summary AC-2")]
    public async Task Both_reads_need_the_permission_and_an_existing_methodology()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => Summary().HandleAsync(404, default));

        Allow("Template.View");
        await Assert.ThrowsAsync<AccessDeniedException>(SummaryAsync);
        await Assert.ThrowsAsync<AccessDeniedException>(() => ListAsync(new BindingListFilter(), new CursorRequest()));
    }

    private void Allow(string permission)
        => _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(permission).Build());

    private MethodologyVersion Script(
        string text, CalculationLevel level = CalculationLevel.Configuration, string number = "1.0", int id = 50)
    {
        var version = ScriptTestKit.NewVersion(_methodology, id, number: number, level: level);
        version.SetScript(text, ScriptCompiler.Hash(text));
        return version;
    }

    private static LiveColumn Column(int id, string code, byte? month = null)
        => ScriptTestKit.Column(id, code, CellDataType.Calculated, month);

    private void AddLive(int tableId, string code, params LiveColumn[] columns) => AddLive(tableId, code, 1, "TPL", columns);

    private void AddLive(int tableId, string code, int templateId, string template, params LiveColumn[] columns)
    {
        _live.Add(ScriptTestKit.Table(code, columns, tableId, template, templateId));
        _tables.Add(new BoundTable(tableId, code, Name(code), false, Version(Current, templateId)));
    }

    private void Bind(int tableId, int columnId, string output, string match = "{}", bool active = true, bool deleted = false)
    {
        var column = _live.SingleOrDefault(t => t.TableDefId == tableId)?.Columns.SingleOrDefault(c => c.Id == columnId)
                     ?? new LiveColumn(columnId, "C" + columnId, CellDataType.Calculated, false, null, null);
        _facts.Add(new BindingFact(
            _facts.Count + 1, tableId, columnId, column.Code, column.DataType, column.IsMonthColumn, column.MonthNumber, deleted,
            output, match, active, column.UnitId));
    }

    /// <summary>Runs the real publication step over the same tables and keeps what it added.</summary>
    private async Task<ScriptMaterialization> PublishAsync(IReadOnlyList<CalculationBinding>? before = null)
    {
        _bindings.ListAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns(before ?? []);
        _bindings.When(b => b.Add(Arg.Any<CalculationBinding>())).Do(call =>
        {
            var added = call.Arg<CalculationBinding>();
            Bind(added.TableDefId, added.ColumnDefId, added.OutputCode, added.MatchJson, added.IsActive);
        });

        return await new ScriptMaterializer(_store, _drafts, ScriptTestKit.Catalog(), _bindings).MaterializeAsync(
            50, MethodologyId, ScriptTestKit.Compile(Text).Script!, new ScriptEnvironment([], _live, []),
            new ScriptMaterializeOptions(Publish: true), default);
    }

    private GetBindingSummaryHandler Summary() => new(_bindings, _drafts, _store, MonthColumnCodes.Default, _access, _user, _clock, ScriptTestKit.Catalog());

    private Task<BindingSummaryDto> SummaryAsync() => Summary().HandleAsync(MethodologyId, default);

    private Task<PagedResult<BindingRowDto>> ListAsync(BindingListFilter filter, CursorRequest page)
        => new GetBindingPageHandler(_bindings, _drafts, _store, MonthColumnCodes.Default, _access, _user, _clock, ScriptTestKit.Catalog())
            .HandleAsync(MethodologyId, filter, page, default);

    private static BoundTemplateVersion Version(int id, int templateId, TemplateVersionStatus status = TemplateVersionStatus.Published)
        => new(
            id, templateId, templateId == 1 ? "TPL" : "TPL2", Name("Template"), "1." + id, status,
            new DateTime(2026, 1, id, 0, 0, 0, DateTimeKind.Utc));

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
