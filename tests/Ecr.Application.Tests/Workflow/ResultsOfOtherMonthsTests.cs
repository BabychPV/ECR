using Ecr.Application.Calculations;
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
/// F335 in a document of a year: a rule checked in February reads the result of January too. An old January number stops the submission of February, or
/// the rule would judge a number that is going to change.
/// </summary>
/// <remarks>
/// Mutations: no question about the months of the rules - the refusals are red; the approval, the calendar or the month without a calculation not looked
/// at - its case is red.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait("Finding", "F335")]
public sealed class ResultsOfOtherMonthsTests
{
    private const long Document = 7;
    private const int January = 202601;
    private const int February = 202602;
    private const int March = 202603;
    private const string TwoMonths = "[F_Total].[M01] + [F_Total].[M02] < 5";
    private static readonly DateTime Changed = new(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc);

    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private CalculationFreshness _january = new(Changed.AddDays(-1), Changed);
    private bool _januaryHasPeriod = true;

    [Theory]
    [InlineData(TwoMonths, February, true)]
    [InlineData("[M01] < [M02]", February, true)] // Checked in every row, the calculated one included.
    [InlineData(TwoMonths, March, false)] // January and February check it.
    [InlineData("[F_Total].[M02] < 5", February, false)]
    [InlineData("[R1].[M01] + [R1].[M02] < 5", February, false)] // Entered numbers.
    [InlineData("[F_Total].[M01] <", February, false)]
    public async Task An_old_result_of_another_month_that_a_rule_reads_stops_the_submission(string rule, int month, bool refused)
    {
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
        _january = january switch
        {
            "fresh" => new CalculationFreshness(Changed, null),
            "approved" => _january with { ApprovedSheets = [1] },
            "never calculated" => new CalculationFreshness(null, null) { NeverCalculated = true },
            _ => _january,
        };
        _januaryHasPeriod = january != "no period";

        Assert.Null(await AskAsync(TwoMonths, February, copy: january == "a copy", year: january != "not a year"));
    }

    /// <summary>A comparison of a January column with a February one, both results.</summary>
    [Theory]
    [InlineData("M01", "M02", true)]
    [InlineData("M02", "M01", true)]
    [InlineData("M02", "M02", false)]
    public async Task So_does_a_comparison(string left, string right, bool refused)
        => Assert.Equal(refused, await AskAsync(rule: null, February, comparison: (left, right)) is not null);

    /// <summary>No rule reads another month: no command more than before.</summary>
    [Fact]
    public async Task Without_such_a_rule_the_other_months_are_not_asked()
    {
        await AskAsync("[F_Total].[M02] < 5", February);

        await _methodologies.DidNotReceiveWithAnyArgs().GetCalculationFreshnessManyAsync(default, default!, default, default);
    }

    private async Task<string?> AskAsync(
        string? rule, int month, bool copy = false, bool year = true, (string Left, string Right)? comparison = null)
    {
        var builder = new TemplateBuilder();
        var sheet = builder.Sheet("Air");
        Assert.Equal(1, sheet.Id);
        var table = builder.Table(sheet, "Main");
        foreach (var code in new[] { "M01", "M02", "M03" })
        {
            builder.Column(table, code, isMonthColumn: true);
        }

        builder.Row(table, "R1");
        builder.Row(table, "F_Total");
        if (rule is not null)
        {
            table.AddValidationRule(new ValidationRule(
                table.Id, EcrCode.Create("R"), ValidationSeverity.Error, scope: 1, rule, new LocalizedText(new Dictionary<string, string> { ["en"] = "R" })));
        }

        var other = builder.Table(sheet, "Other");
        builder.Column(other, "M01", isMonthColumn: true);
        builder.Column(other, "M02", isMonthColumn: true);
        builder.Row(other, "F_Total");
        var versions = Substitute.For<ITemplateVersionStore>();
        versions.ListFormulaDependenciesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        if (comparison is { } compared)
        {
            var relation = new TableRelationDef(EcrCode.Create("REL"), table.Id, other.Id, TableRelationKind.Check, "{}");
            relation.Update(
                table.Id, other.Id, TableRelationKind.Check, "{}",
                $$"""{"left":"{{compared.Left}}","right":"{{compared.Right}}","tolerance":"0","severity":"Block"}""", 0, true);
            versions.ListTableRelationsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([relation]);
        }

        var snapshot = builder.Build() with { HasActiveRollupOrCheck = comparison is not null, YearLayout = year };
        _methodologies.GetCalculationFreshnessAsync(Document, month, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(Changed, null));
        _methodologies.GetCalculationFreshnessManyAsync(
                Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(1)
                .ToDictionary(m => m, m => m == January ? _january : new CalculationFreshness(Changed, null)));
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStatesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>()
                .ToDictionary(m => m, m => m == January && !_januaryHasPeriod ? (PeriodState?)null : PeriodState.Open));
        periods.FindRecalculationWindowAsync(Document, Arg.Any<CancellationToken>()).Returns(RecalculationWindowState.Open);

        var refusal = await SubmitBlockChecks.FindStaleMethodologyResultsAsync(
            _methodologies, versions, scriptRuntime: null, Substitute.For<IAccessDecisionService>(), Person(), snapshot, 1, [table.Id, other.Id], [5],
            Document, month, CancellationToken.None,
            new OldNumbersRead(
                _methodologies, versions, snapshot, 1, Document, month, periods, yearLayout: year, readerCopy: copy ? (sheet.Id, 9L) : null));
        return refusal?.Details?["messageKey"] as string;
    }

    private static AccessProfile Person() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(), CacheKey = "p", UserId = 1, SecurityStamp = "s", Permissions = new HashSet<string>(),
        Grants = new Dictionary<string, GrantLevel>(), Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
    };
}
