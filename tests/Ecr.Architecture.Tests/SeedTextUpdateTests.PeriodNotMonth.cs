using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

public sealed partial class SeedTextUpdateTests
{
    /// <summary>Texts where a month is really a month, by reason. A star at the end: all keys that begin so.</summary>
    private static readonly Dictionary<string, string[]> MonthIsMeant = new(StringComparer.Ordinal)
    {
        ["the year layout, which only a project of months has"] =
        [
            "document.calcIssues.yearNumber.title", "document.formulaErrors.yearNumber", "document.yearLink.unavailable",
            "documents.migrateRefusalNonMonthConflict", "documents.migrateWarnEffectiveFromJanuary", "documents.migrateWarnMoreDifferences",
            "err.ECR-DOC-4091.otherMonthBusy", "err.ECR-DOC-4091.otherMonthBusyHidden", "err.ECR-ROW-0409.sharedValueOfApprovedMonths",
            "err.ECR-ROW-0409.sharedValueOfApprovedMonthsAndHidden", "err.ECR-ROW-0409.sharedValueOfApprovedMonthsHidden",
            "err.ECR-SCHM-0422.migrateNonMonthConflict", "err.ECR-SCHM-0422.migrateNonMonthConflictMore", "grid.calcError.yearNumber",
            "inspector.history.ownerPeriodNote", "inspector.issues.calc.yearHeld.*", "inspector.issues.calc.yearMissing.why",
            "inspector.issues.calc.yearNumber.*", "inspector.issues.calc.yearOutdated.why", "sheet.inputClosedYearTotalHint",
            "sourceImpact.wholeYear.*", "sourceImpact.why.annualAnchor",
        ],
        ["sources are read by calendar months"] =
        [
            "coverageEvents.event*", "err.ECR-INT-0409.bindingRoutedTable", "err.ECR-INT-0422.*", "err.ECR-REQ-0422.dryRunInvalid",
            "err.ECR-REQ-0422.sourceColumnsStart", "piBinding.*", "piEvents.*", "piWizard.*", "sourceEvents.*", "sources.*",
        ],
        ["calculation streams are kept by calendar months"] =
        [
            "err.ECR-CALC-0409.calcSubject*", "err.ECR-CALC-0422.calcSubject*", "err.ECR-CALC-0422.simulatePeriodInvalid",
            "err.ECR-REG-0422.gasCompositionMonthStart", "err.ECR-REQ-0422.calcSubjectReopenReasonRequired", "extcalc.*", "flaring.*",
            "gasComposition.editor.*", "jobs.calcSubject*", "permission.Calculation.ReopenSubjectPeriod", "projects.purge.stream*",
            "projects.streamRules.ownerlessInfo",
        ],
        ["report data has the calendar month"] =
        [
            "err.ECR-RDS-*", "rds.*", "reportDatasets.*",
        ],
        ["columns or rows for single months, which only a project of months has"] =
        [
            "audit.reason.versionPath", "audit.reason.versionPathCut", "calcResults.yearChipHint", "calcResults.yearNote", "cellSource.noWindow",
            "cellSource.windowMonth", "columns.*", "consistency.finding.BINDING_YEAR_COLUMN", "consistency.finding.MONTHS_IN_ROWS_*",
            "consistency.rule.MONTHS_IN_ROWS", "document.calcIssues.inputsByMonth.title",
            "document.inputsByMonthRows.*", "documentMove.waiting.relocated", "documents.migrateKindMonthLinkConflict",
            "documents.migrateRefusalMonthLinkConflict", "enum.columnKind.*", "err.ECR-REQ-0422.editAssignmentLevelSliceInvalid",
            "err.ECR-SCHM-0422.migrateMonthLinkConflict", "err.ECR-TMPL-0422.*", "expr.*", "grid.monthMakeDecision", "grid.monthMakeReturn",
            "import.preview.packageRejectedHint", "inspector.attention.lockedRowMany", "inspector.attention.lockedRowOne",
            "inspector.issues.calc.inputsByMonth.*", "inspector.issues.rowMonths.*", "methodologies.bindKind.monthNotLinked",
            "methodologies.bindNext.monthNotLinked", "methodologies.bindNext.outputMissing", "methodologies.bindNext.outputWithoutColumn",
            "permits.editor.dialogs.addRule.namePlaceholder", "permits.editor.dialogs.addSeries.checkHint", "permits.editor.dialogs.addSeries.title",
            "permits.editor.dialogs.addTable.addMonths", "permits.editor.table.addSeries", "projects.rule.kind.monthly", "projects.rule.labelMonthly",
            "rows.month", "rows.monthHint", "rows.monthNone", "script.*", "tableDef.layoutMonthsInColumns", "tableDef.layoutMonthsInRows",
            "tablePreview.monthsInColumns", "tablePreview.monthsInRows", "template.layout.*", "templatePackage.msg.formerReaderRules",
            "templates.connections.yearColumn",
        ],
        ["a calendar month: a date, a schedule or a time limit"] =
        [
            "audit.archiveWindow", "audit.fromArchiveHint", "dates.*", "err.ECR-CELL-0422.ambiguousDate", "err.ECR-CELL-0422.importAmbiguousDate",
            "err.ECR-HDR-0422.ambiguousDate", "err.ECR-HDR-4223.permitChangeMidMonth", "err.ECR-REG-0422.valueAmbiguousDate",
            "err.ECR-REQ-0422.auditRetentionOutOfRange", "inspector.noHistoryHint", "jobStats.periodMonth", "permits.history.addedWhole",
            "permits.page.paste.issueDate", "permits.page.row.notDate", "registries.list.statChanged", "schedule.*", "security.session.*",
        ],
        ["names the choice \"From month\", which only a project of months has"] =
        [
            "documents.migrateFromMonthHint", "documents.migrateFromMonthLabel", "documents.migrateRangeFromMonth",
            "err.ECR-INT-0409.legacyMapVersionSplit", "err.ECR-SCHM-0422.migrateFromMonthDisabled", "err.ECR-SCHM-0422.migrateFromMonthRequired",
            "err.ECR-SCHM-0422.migrateWholeProjectMultiVersion",
        ],
        ["the twelve months of a year"] =
        [
            "calcResults.allMonths", "calcResults.allMonthsHint", "calcResults.drawer.*", "calcResults.exportIntro", "calcResults.exportLongHint",
            "calcResults.exportPivot", "calcResults.gridLabel", "calcResults.legend.picked", "calcResults.notAdditive", "calcResults.subtitle",
            "calcResults.totalOf", "document.strip.label", "documents.months", "documents.strip.legend", "documents.yearOnlyNote",
            "documents.yearStripLabel", "health.facts.hse400Source.approvedMonths",
        ],
        ["says a month or a quarter"] =
        [
            "nav.periods.description",
        ],
    };

    /// <summary>
    /// J17: one text serves a project of months and a project of quarters, so it says "period"; which month or quarter it is, its parameters
    /// say. In a project of quarters "return these months to work" names something that is not there. Every key is asked: a new text about a
    /// month is either said of a period or is put into the list with the reason.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Finding", "J17")]
    public void No_text_of_a_project_of_quarters_speaks_of_months()
    {
        var speaking = CatalogRows(SeedSql.Text)
            .Where(r => MonthWord().IsMatch(ParameterOf().Replace(r.Value, string.Empty)))
            .ToList();
        var meant = MonthIsMeant.Values.SelectMany(keys => keys).ToList();

        var months = speaking
            .Where(r => !meant.Any(entry => Names(entry, r.Key.Item1)))
            .Select(r => $"  {r.Key.Item1} ({r.Key.Item2}): {r.Value}")
            .ToList();
        Assert.True(months.Count == 0, $"Texts that speak of months ({months.Count}):{Environment.NewLine}{string.Join(Environment.NewLine, months)}");

        var needless = meant.Where(entry => !speaking.Any(r => Names(entry, r.Key.Item1))).ToList();
        Assert.True(needless.Count == 0, "No month in them any more: " + string.Join(", ", needless));
        Assert.Equal(meant.Count, meant.Distinct(StringComparer.Ordinal).Count());
    }

    private static bool Names(string entry, string key)
        => entry.EndsWith('*') ? key.StartsWith(entry[..^1], StringComparison.Ordinal) : string.Equals(entry, key, StringComparison.Ordinal);

    [GeneratedRegex(
        @"\bmonths?\b|месяц|\bай(?:лар\w*|ды|да|ы|ын|дың|ға|ында|дағы|ына|дан|ыңыз\w*)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MonthWord();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex ParameterOf();
}
