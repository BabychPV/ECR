using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

public sealed partial class SeedTextUpdateTests
{
    /// <summary>The refusals a person gets at work with a document, and the words of the screen about a move of it.</summary>
    private static readonly string[] SaidInProjectsOfAnyPeriods =
    [
        "err.ECR-SUB-4221.", "err.ECR-ACCS-0403.", "err.ECR-DOC-0409.", "err.ECR-DOC-4091.", "err.ECR-PRD-", "err.ECR-CALC-4221.", "err.ECR-ROW-0409.",
        "err.ECR-CALC-0409.sheets", "err.ECR-JOB-0409.", "err.ECR-SCHM-0422.migrate", "err.ECR-CALC-0422.binding", "err.ECR-PRM-", "err.ECR-REG-0422.",
        "documents.migrate", "deny.", "grid.formulasReady.", "document.head.wait",
    ];

    /// <summary>Texts where a month is meant, with the reason.</summary>
    private static readonly Dictionary<string, string> MonthIsMeant = new(StringComparer.Ordinal)
    {
        ["err.ECR-REG-0422.valueAmbiguousDate"] = "the day and the month of a date",
        ["err.ECR-REG-0422.gasCompositionMonthStart"] = "the first day of a calendar month",
        ["err.ECR-SCHM-0422.migrateMonthLinkConflict"] = "columns for single months: only a project of months has them",
        ["documents.migrateRefusalMonthLinkConflict"] = "the same",
        ["documents.migrateKindMonthLinkConflict"] = "the same",
        ["err.ECR-SCHM-0422.migrateNonMonthConflict"] = "the year layout: only a project of months has it",
        ["err.ECR-SCHM-0422.migrateNonMonthConflictMore"] = "the same",
        ["documents.migrateRefusalNonMonthConflict"] = "the same",
        ["documents.migrateWarnMoreDifferences"] = "the same",
        ["documents.migrateWarnEffectiveFromJanuary"] = "the same",
        ["err.ECR-DOC-4091.otherMonthBusy"] = "a number shared by the year: only the year layout has it",
        ["err.ECR-DOC-4091.otherMonthBusyHidden"] = "the same",
        ["err.ECR-ROW-0409.sharedValueOfApprovedMonths"] = "the same",
        ["err.ECR-ROW-0409.sharedValueOfApprovedMonthsHidden"] = "the same",
        ["err.ECR-ROW-0409.sharedValueOfApprovedMonthsAndHidden"] = "the same",
        ["documents.migrateRangeFromMonth"] = "the name of the choice \"From month\"",
        ["documents.migrateFromMonthLabel"] = "its field",
        ["documents.migrateFromMonthHint"] = "its field",
        ["err.ECR-SCHM-0422.migrateFromMonthRequired"] = "names that choice",
        ["err.ECR-SCHM-0422.migrateFromMonthDisabled"] = "names that choice",
        ["err.ECR-SCHM-0422.migrateWholeProjectMultiVersion"] = "names that choice",
    };

    /// <summary>
    /// J17: one text serves a project of months and a project of quarters, so a refusal says "period"; which month or quarter it is, its
    /// parameters say. In a project of quarters "return these months to work" names something that is not there.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Finding", "J17")]
    public void No_refusal_of_a_project_of_quarters_speaks_of_months()
    {
        var catalog = CatalogRows(SeedSql.Text);
        var said = catalog
            .Where(r => SaidInProjectsOfAnyPeriods.Any(start => r.Key.Item1.StartsWith(start, StringComparison.Ordinal)))
            .ToList();
        Assert.True(said.Count > 500, $"only {said.Count} texts were found");

        var months = said
            .Where(r => !MonthIsMeant.ContainsKey(r.Key.Item1) && MonthWord().IsMatch(ParameterOf().Replace(r.Value, string.Empty)))
            .Select(r => $"  {r.Key.Item1} ({r.Key.Item2}): {r.Value}")
            .ToList();
        Assert.True(months.Count == 0, $"Texts that speak of months ({months.Count}):{Environment.NewLine}{string.Join(Environment.NewLine, months)}");

        var needless = MonthIsMeant.Keys.Where(key => !said.Any(r => r.Key.Item1 == key && MonthWord().IsMatch(r.Value))).ToList();
        Assert.True(needless.Count == 0, "No month in them any more: " + string.Join(", ", needless));
    }

    [GeneratedRegex(@"\bmonths?\b|месяц|\bай(?:лар\w*|ды|да|ы|ын|дың|ға)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MonthWord();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex ParameterOf();
}
