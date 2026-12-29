using Ecr.Application.Calculations;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// F335: a rule checked in February reads the result of January too, and a comparison reads the result of another sheet. An old number there stops the
/// submission, or the check would judge a number that is going to change. The live list says the same as the refusal.
/// </summary>
/// <remarks>
/// Mutations: no question about what is read elsewhere - the refusals are red; the approval, the calendar or the month without a calculation not looked
/// at - its case is red; the live list not asked about other months - "says the same" is red; a question for each month - the count is red.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait("Finding", "F335")]
public sealed class ResultsReadElsewhereTests
{
    private const long Document = 7;
    private const int January = 202601;
    private const int February = 202602;
    private const int March = 202603;
    private const string TwoMonths = "[F_Total].[M01] + [F_Total].[M02] < 5";
    private static readonly DateTime Ran = new(2026, 3, 4, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Changed = Ran.AddDays(1);

    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();

    /// <summary>Inputs changed after the calculation: month and table.</summary>
    private readonly HashSet<(int Month, string Table)> _changed = [];
    private Func<int, CalculationFreshness, CalculationFreshness> _state = (_, state) => state;
    private bool _januaryHasPeriod = true;
    private AccessProfile _person = Person(sees: true, recalculates: true);

    /// <summary>What the sheet "Air" compares with the sheet "Water" or with its own second table.</summary>
    private sealed record Comparison(string Left, string Right, string Severity = "Block", string Table = "Far");

    [Theory]
    [InlineData(TwoMonths, February, true)]
    [InlineData("[M01] < [M02]", February, true)] // Checked in every row, the calculated one included.
    [InlineData(TwoMonths, March, false)] // January and February check it.
    [InlineData("[F_Total].[M02] < 5", February, false)]
    [InlineData("[R1].[M01] + [R1].[M02] < 5", February, false)] // Entered numbers.
    [InlineData("[F_Total].[M01] <", February, false)]
    public async Task An_old_result_of_another_month_that_a_rule_reads_stops_the_submission(string rule, int month, bool refused)
    {
        _changed.Add((January, "Main"));

        var refusal = await AskAsync(rule, month);

        Assert.Equal(refused, refusal is not null);
        Assert.Equal(refused, SubmitBlockChecks.IsAboutOtherMonths(refusal));
    }

    /// <summary>A number that is up to date, that nobody can make new, or that is not there, is not an old one to wait for.</summary>
    [Theory]
    [InlineData("fresh")]
    [InlineData("approved")]
    [InlineData("no period")]
    [InlineData("never calculated")]
    [InlineData("a copy")]
    [InlineData("not a year")]
    public async Task Nothing_else_stops_it(string january)
    {
        if (january != "fresh")
        {
            _changed.Add((January, "Main"));
        }

        _state = (month, state) => month != January ? state : january switch
        {
            "approved" => state with { ApprovedSheets = [1] },
            "never calculated" => new CalculationFreshness(null, null) { NeverCalculated = true },
            _ => state,
        };
        _januaryHasPeriod = january != "no period";

        Assert.Null(await AskAsync(TwoMonths, February, copy: january == "a copy", year: january != "not a year"));
    }

    /// <summary>A comparison within the sheet, of a January column with a February one, both results.</summary>
    [Theory]
    [InlineData("M01", "M02", true)]
    [InlineData("M02", "M01", true)]
    [InlineData("M02", "M02", false)]
    public async Task So_does_a_comparison(string left, string right, bool refused)
    {
        _changed.Add((January, "Main"));

        Assert.Equal(refused, await AskAsync(rule: null, February, new Comparison(left, right, Table: "Other")) is not null);
    }

    /// <summary>
    /// The other sheet is asked in the month its column says, whether the two numbers agree or not: nothing here says that they differ. A comparison
    /// that only informs holds nothing.
    /// </summary>
    [Theory]
    [InlineData("M02", February, "Block", true)]
    [InlineData("M02", February, "Warn", true)]
    [InlineData("M02", February, "Info", false)]
    [InlineData("M02", January, "Block", false)]
    [InlineData("M01", January, "Block", true)]
    [InlineData("M01", January, "Warn", true)]
    [InlineData("M01", February, "Block", false)]
    public async Task An_old_number_of_the_other_sheet_stops_it_too(string column, int changed, string severity, bool refused)
    {
        _changed.Add((changed, "Far"));

        var refusal = await AskAsync(rule: null, February, new Comparison("M02", column, severity));

        Assert.Equal(refused, refusal is not null);
        Assert.Equal(refused && changed == January, SubmitBlockChecks.IsAboutOtherMonths(refusal));
    }

    /// <summary>
    /// A person may submit against a warning. One who can't see the other sheet, or can't start its recalculation, would be held by it for good; an
    /// error waits all the same.
    /// </summary>
    [Theory]
    [InlineData("Warn", true, true, true)]
    [InlineData("Warn", false, true, false)]
    [InlineData("Warn", true, false, false)]
    [InlineData("Warn", false, false, false)]
    [InlineData("Block", false, false, true)]
    public async Task A_warning_holds_only_who_can_do_something(string severity, bool sees, bool recalculates, bool refused)
    {
        _person = Person(sees, recalculates);
        _changed.Add((January, "Far"));
        Assert.Equal(refused, await AskAsync(rule: null, February, new Comparison("M02", "M01", severity)) is not null);

        _changed.Clear();
        _changed.Add((February, "Far"));
        Assert.Equal(refused, await AskAsync(rule: null, February, new Comparison("M02", "M02", severity)) is not null);
    }

    /// <summary>Not in a year document: a month column is a column like any other, and its result is kept in the checked month.</summary>
    [Fact]
    public async Task Without_a_year_the_other_sheet_is_asked_in_the_checked_month()
    {
        _changed.Add((February, "Far"));

        Assert.NotNull(await AskAsync(rule: null, February, new Comparison("M02", "M01"), year: false));
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("not in the document")]
    [InlineData("a copy")]
    public async Task Another_sheet_that_nobody_can_calculate_does_not_stop_it(string other)
    {
        _changed.Add((February, "Far"));
        _state = (_, state) => other switch
        {
            "approved" => state with { ApprovedSheets = [FarSheet] },
            "not in the document" => state with { IncludedSheets = [1] },
            _ => state,
        };

        Assert.Null(await AskAsync(rule: null, February, new Comparison("M02", "M02"), copy: other == "a copy"));
    }

    /// <summary>The compared sheet has numbers of its own only: it is still compared with a result.</summary>
    [Fact]
    public async Task A_sheet_without_methodologies_is_asked_too()
    {
        _changed.Add((February, "Far"));

        Assert.NotNull(await AskAsync(rule: null, February, new Comparison("M02", "M02"), ownMethodology: false));
    }

    /// <summary>The live list asks only when something may be out of date, and that has to include what the refusal knows.</summary>
    [Theory]
    [InlineData(TwoMonths, null, January, "Main")]
    [InlineData(null, "M01", January, "Far")]
    [InlineData(null, "M02", February, "Far")]
    [InlineData(TwoMonths, null, March, "Main")]
    [InlineData(null, "M01", February, "Main")]
    public async Task The_live_list_says_the_same(string? rule, string? column, int changed, string table)
    {
        _changed.Add((changed, table));
        var comparison = column is null ? null : new Comparison("M02", column);

        var refusal = await AskAsync(rule, February, comparison);
        var listed = await ListAsync(rule, February, comparison);

        Assert.Equal(refusal, listed);
        Assert.Equal(changed == March, refusal is null);
    }

    /// <summary>No rule reads another month or sheet: no command more than before.</summary>
    [Fact]
    public async Task Without_such_a_rule_nothing_else_is_asked()
    {
        await AskAsync("[F_Total].[M02] < 5", February);

        await _methodologies.DidNotReceiveWithAnyArgs().GetCalculationFreshnessManyAsync(default, default!, default, default);
        Assert.Single(Asked());
    }

    /// <summary>With nothing out of date a comparison with another sheet costs no command more; with old numbers as many for eleven months as for one.</summary>
    [Fact]
    public async Task The_number_of_commands_does_not_grow()
    {
        await AskAsync(rule: null, February, new Comparison("M02", "M02"));
        Assert.Single(Asked());

        var ofOne = await CountAsync(1);
        var ofEleven = await CountAsync(11);

        Assert.Equal(ofOne, ofEleven);

        async Task<int> CountAsync(int months)
        {
            _changed.Clear();
            _changed.UnionWith(Enumerable.Range(January, months).Select(m => (m, "Main")));
            _methodologies.ClearReceivedCalls();
            var sum = string.Join(" + ", Enumerable.Range(1, 12).Select(m => $"[F_Total].[M{m:00}]"));
            Assert.NotNull(await AskAsync($"{sum} < 5", 202612));
            return Asked().Count;
        }
    }

    private const int FarSheet = 900;

    private List<NSubstitute.Core.ICall> Asked()
        => [.. _methodologies.ReceivedCalls().Where(c => c.GetMethodInfo().Name is nameof(IMethodologyStore.GetCalculationFreshnessAsync)
            or nameof(IMethodologyStore.GetCalculationFreshnessManyAsync) or nameof(IMethodologyStore.GetLastInputByTableAsync)
            or nameof(IMethodologyStore.GetMethodologyIdsBoundToTablesAsync))];

    private async Task<string?> AskAsync(
        string? rule, int month, Comparison? comparison = null, bool copy = false, bool year = true, bool ownMethodology = true)
    {
        var (snapshot, sheet) = Arrange(rule, comparison, year);
        var refusal = await SubmitBlockChecks.FindStaleMethodologyResultsAsync(
            _methodologies, _versions, scriptRuntime: null, Access(snapshot), _person, snapshot, 1, [.. sheet.Tables.Select(t => t.Id)],
            ownMethodology ? [5] : [], Document, month, CancellationToken.None,
            new OldNumbersRead(
                _methodologies, _versions, snapshot, 1, Document, month, Periods(), yearLayout: year, readerCopy: copy ? (sheet.Id, 9L) : null));
        return refusal?.Details?["messageKey"] as string;
    }

    /// <summary>The mark of the sheet "Air" on the page.</summary>
    private async Task<string?> ListAsync(string? rule, int month, Comparison? comparison)
    {
        var (snapshot, sheet) = Arrange(rule, comparison, year: true);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(1, Arg.Any<CancellationToken>()).Returns(snapshot);
        var router = Substitute.For<IMonthColumnRouter>();
        router.RoutesComputedVersion(1).Returns(true);
        router.GetDocumentAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, 1));
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([.. snapshot.Sheets.SelectMany(s => s.Tables).Select(t => new TableInstanceRef(t.Id, Document, t.Id, 1, month))]);
        var tables = sheet.Tables.Select(t => t.Id).ToHashSet();

        var found = await SheetMonthState.LiveStaleMessagesOfMonthAsync(
            new StaleCheckDependencies(_methodologies, _versions, null, Access(snapshot), _person, Periods(), router), metadata, rows, tables, Document,
            new PeriodKey(month), CancellationToken.None);

        return found.FirstOrDefault(m => tables.Contains(m.TableDefId))?.MessageKey;
    }

    private (TemplateVersionSnapshot Snapshot, SheetDef Sheet) Arrange(string? rule, Comparison? comparison, bool year)
    {
        var builder = new TemplateBuilder();
        var sheet = builder.Sheet("Air");
        Assert.Equal(1, sheet.Id);
        var table = Table(builder, sheet, "Main");
        if (rule is not null)
        {
            table.AddValidationRule(new ValidationRule(
                table.Id, EcrCode.Create("R"), ValidationSeverity.Error, scope: 1, rule, new LocalizedText(new Dictionary<string, string> { ["en"] = "R" })));
        }

        var tables = new Dictionary<string, TableDef> { ["Main"] = table, ["Other"] = Table(builder, sheet, "Other") };
        var water = builder.Sheet("Water");
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(water, FarSheet);
        tables["Far"] = Table(builder, water, "Far");

        _versions.ListFormulaDependenciesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        if (comparison is not null)
        {
            var other = tables[comparison.Table];
            var relation = new TableRelationDef(EcrCode.Create("REL"), table.Id, other.Id, TableRelationKind.Check, "{}");
            relation.Update(
                table.Id, other.Id, TableRelationKind.Check, "{}",
                $$"""{"left":"{{comparison.Left}}","right":"{{comparison.Right}}","tolerance":"0","severity":"{{comparison.Severity}}"}""", 0, true);
            _versions.ListTableRelationsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([relation]);
        }

        CalculationFreshness StateOf(int month, IReadOnlyCollection<int>? asked)
        {
            DateTime? at = _changed.Any(c => c.Month == month && asked?.Contains(tables[c.Table].Id) != false) ? Changed : null;
            return _state(month, new CalculationFreshness(Ran, at) { RunStartedAt = Ran, LastInputAt = at });
        }

        _methodologies.GetCalculationFreshnessAsync(
                Document, Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(call => StateOf(call.ArgAt<int>(1), call.ArgAt<IReadOnlyCollection<int>?>(2)));
        _methodologies.GetCalculationFreshnessManyAsync(
                Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(1)
                .ToDictionary(m => m, m => StateOf(m, call.ArgAt<IReadOnlyCollection<int>?>(2))));
        _methodologies.GetLastInputByTableAsync(
                Document, Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => _changed
                .Where(c => c.Month == call.ArgAt<int>(1) && call.ArgAt<IReadOnlyCollection<int>>(3).Contains(tables[c.Table].Id))
                .ToDictionary(c => tables[c.Table].Id, _ => Changed));
        _methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([5]);
        return (builder.Build() with { HasActiveRollupOrCheck = comparison is not null, YearLayout = year }, sheet);
    }

    private static TableDef Table(TemplateBuilder builder, SheetDef sheet, string code)
    {
        var table = builder.Table(sheet, code);
        for (var month = 1; month <= 12; month++)
        {
            builder.Column(table, $"M{month:00}", isMonthColumn: true);
        }

        builder.Row(table, "R1");
        builder.Row(table, "F_Total");
        return table;
    }

    private IPeriodStore Periods()
    {
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStatesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>()
                .ToDictionary(m => m, m => m == January && !_januaryHasPeriod ? (PeriodState?)null : PeriodState.Open));
        periods.FindRecalculationWindowAsync(Document, Arg.Any<CancellationToken>()).Returns(RecalculationWindowState.Open);
        return periods;
    }

    private static IAccessDecisionService Access(TemplateVersionSnapshot snapshot)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));
        return access;
    }

    private static AccessProfile Person(bool sees, bool recalculates)
    {
        var person = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Submit);
        if (!sees)
        {
            person.Deny(ResourceKind.Sheet, FarSheet);
        }

        return recalculates ? person.Permission("Document.View").Permission("Calculation.Recalculate").Build() : person.Build();
    }
}
