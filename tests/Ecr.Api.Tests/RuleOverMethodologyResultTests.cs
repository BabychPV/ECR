using System.Net;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F335: a rule of validation, or a comparison of two tables, over a column that a methodology fills. The result is not stored in the cell, so the rule
/// said "did not return a logical answer" in every row, whatever the number was. It is computed by the number the grid shows.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F335")]
public sealed class RuleOverMethodologyResultTests(SqlServerFixture sql)
{
    /// <summary>40 breaks the limit: the check names it, the submission is refused. 20 does not: neither has anything to say.</summary>
    [Fact]
    public async Task A_rule_judges_the_number_the_grid_shows()
    {
        var seen = await new MethodologyScriptEndToEndTests(sql).RuleOverResultAsync(comparison: false);

        Assert.Equal(["over: check names RULE_F335", "over: submission 422 names RULE_F335", "under: check silent", "under: submission 204"], seen);
    }

    /// <summary>The same for a comparison of two columns, one of which is a result.</summary>
    [Fact]
    public async Task A_comparison_takes_the_number_the_grid_shows()
    {
        var seen = await new MethodologyScriptEndToEndTests(sql).RuleOverResultAsync(comparison: true);

        Assert.Equal(["over: check names RULE_F335", "over: submission 422 names RULE_F335", "under: check silent", "under: submission 204"], seen);
    }

    /// <summary>The month was calculated and the row has no number: a warning that the person confirms, not a refusal for good.</summary>
    [Fact]
    public async Task A_result_that_is_missing_is_a_warning_to_confirm()
    {
        var (asked, confirmed) = await new MethodologyScriptEndToEndTests(sql).RuleOverMissingResultAsync();

        Assert.True(asked.Status == HttpStatusCode.UnprocessableEntity, $"{(int)asked.Status} {asked.Body}");
        Assert.Contains("RULE_F335", asked.Body, StringComparison.Ordinal);
        Assert.True(confirmed.Status == HttpStatusCode.NoContent, confirmed.Body);
    }

    /// <summary>Two sheets that contradict each other: neither is submitted, and the refusal of each names the comparison and the other sheet.</summary>
    [Fact]
    public async Task A_comparison_with_another_sheet_stops_the_submission_of_both()
    {
        var seen = await new MethodologyScriptEndToEndTests(sql).ComparedSheetsAsync();

        Assert.Equal(
            ["over: first 422 names RULE_F335 and the other sheet", "over: second 422 names RULE_F335 and the other sheet", "under: first 204", "under: second 204"],
            seen);
    }

    /// <summary>The other sheet holds an old number: its recalculation is asked for, not the difference it may remove.</summary>
    [Fact]
    public async Task An_old_number_of_the_other_sheet_is_not_a_difference()
    {
        var (status, body) = await new MethodologyScriptEndToEndTests(sql).ComparedWithOldNumberAsync();

        Assert.True(status == HttpStatusCode.UnprocessableEntity, $"{(int)status} {body}");
        Assert.Contains("err.ECR-SUB-4221.staleSource", body, StringComparison.Ordinal);
        Assert.DoesNotContain("RULE_F335", body, StringComparison.Ordinal);
    }

    /// <summary>An old or missing number is said once, by the text that tells what to do; the rule over it says nothing beside.</summary>
    [Theory]
    [InlineData(true, "err.ECR-SUB-4221.staleMethodologyResults")]
    [InlineData(false, "err.ECR-SUB-4221.neverCalculated")]
    public async Task An_old_or_missing_number_is_told_once(bool calculated, string key)
    {
        var (check, submitted) = await new MethodologyScriptEndToEndTests(sql).RuleOverOldNumberAsync(calculated);

        Assert.True(submitted.Status == HttpStatusCode.UnprocessableEntity, $"{(int)submitted.Status} {submitted.Body}");
        foreach (var body in new[] { check.Body, submitted.Body })
        {
            Assert.True(body.Contains(key, StringComparison.Ordinal), $"Another reason: {body}");
            Assert.DoesNotContain("RULE_F335", body, StringComparison.Ordinal);
        }
    }
}

/// <summary>F335: the stand of <see cref="RuleOverMethodologyResultTests"/>.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    private const string ResultRule = "RULE_F335";

    /// <summary>Result = value * 4. The limit is 30: 10 gives 40, 5 gives 20.</summary>
    internal async Task<List<string>> RuleOverResultAsync(bool comparison)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        if (comparison)
        {
            // 40 - 4 and 20 - 4 against the one row of the other table.
            await AddResultComparisonAsync(s, b, tolerance: 20).ConfigureAwait(true);
        }
        else
        {
            await AddResultRuleAsync(s, ValidationSeverity.Error).ConfigureAwait(true);
        }

        using var restarted = AppWithoutAutomaticRecalculation();
        using var author = await SignInAsync(restarted, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var seen = new List<string>();
        await LookAsync("over").ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 5m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await LookAsync("under").ConfigureAwait(true);
        return seen;

        async Task LookAsync(string moment)
        {
            var check = await WorkflowAsync(author, s, "validate", new { periodKey = s.PeriodKey }).ConfigureAwait(true);
            Assert.True(check.Status == HttpStatusCode.OK, check.Body);
            seen.Add($"{moment}: check {(check.Body.Contains(ResultRule, StringComparison.Ordinal) ? $"names {ResultRule}" : "silent")}");
            var submitted = await SubmitAsync(author, s).ConfigureAwait(true);
            var named = submitted.Body.Contains(ResultRule, StringComparison.Ordinal) ? $" names {ResultRule}" : string.Empty;
            seen.Add($"{moment}: submission {(int)submitted.Status}{named}");
        }
    }

    /// <summary>The methodology takes no row of the sheet; the rule is over its column.</summary>
    internal async Task<((HttpStatusCode Status, string Body) Asked, (HttpStatusCode Status, string Body) Confirmed)> RuleOverMissingResultAsync()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, u) = await UnseenStandAsync(app, calculate: false, noNumbers: true).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Empty(await ResultsAsync(u.Worker, s).ConfigureAwait(true));
        await AddResultRuleAsync(s, ValidationSeverity.Error).ConfigureAwait(true);

        using var restarted = AppWithoutAutomaticRecalculation();
        using var author = await SignInAsync(restarted, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var asked = await WorkflowAsync(
            author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = false }).ConfigureAwait(true);
        return (asked, await SubmitAsync(author, s).ConfigureAwait(true));
    }

    /// <summary>The compared tables stay in two sheets.</summary>
    internal async Task<List<string>> ComparedSheetsAsync()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        await AddResultComparisonAsync(s, b, tolerance: 20, onOneSheet: false).ConfigureAwait(true);
        using var restarted = AppWithoutAutomaticRecalculation();
        using var author = await SignInAsync(restarted, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var seen = new List<string>();
        await LookAsync("over").ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 5m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await LookAsync("under").ConfigureAwait(true);
        return seen;

        async Task LookAsync(string moment)
        {
            foreach (var (name, sheet) in new[] { ("first", s.Document.SheetDefId), ("second", b.Document.SheetDefId) })
            {
                var (status, body) = await SubmitAsync(author, s, sheet).ConfigureAwait(true);
                var named = body.Contains(ResultRule, StringComparison.Ordinal) ? $" names {ResultRule}" : string.Empty;
                var place = body.Contains("The other number is in table", StringComparison.Ordinal) ? " and the other sheet" : string.Empty;
                seen.Add($"{moment}: {name} {(int)status}{named}{place}");
            }
        }
    }

    /// <summary>The first sheet is changed and not calculated; the second one, which is compared with it, is submitted.</summary>
    internal async Task<(HttpStatusCode Status, string Body)> ComparedWithOldNumberAsync()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        await AddResultComparisonAsync(s, b, tolerance: 20, onOneSheet: false).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 5m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        using var restarted = AppWithoutAutomaticRecalculation();

        // A recalculation that waits is the first reason of a refusal, and only then the old or missing number.
        await DocumentRecalculationWait.UntilSettledAsync(restarted, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
        using var author = await SignInAsync(restarted, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        return await WorkflowAsync(
            author, s, "submit", new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
    }

    /// <summary>A rule over a result that is out of date, or that was never calculated.</summary>
    internal async Task<((HttpStatusCode Status, string Body) Check, (HttpStatusCode Status, string Body) Submitted)> RuleOverOldNumberAsync(bool calculated)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, u) = await UnseenStandAsync(app, calculated).ConfigureAwait(true);
        await AddResultRuleAsync(s, ValidationSeverity.Error).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 30m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        using var restarted = AppWithoutAutomaticRecalculation();

        // A recalculation that waits is the first reason of a refusal, and only then the old or missing number.
        await DocumentRecalculationWait.UntilSettledAsync(restarted, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
        using var author = await SignInAsync(restarted, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        return (
            await WorkflowAsync(author, s, "validate", new { periodKey = s.PeriodKey }).ConfigureAwait(true),
            await SubmitAsync(author, s).ConfigureAwait(true));
    }

    private static async Task AddResultRuleAsync(Stand s, ValidationSeverity severity)
    {
        await using var db = s.Builder.CreateContext();
        db.ValidationRules.Add(new ValidationRule(
            s.Document.TableDefId, EcrCode.Create(ResultRule), severity, scope: 1, $"[{s.Calculated[0].Code}] <= 30", Name($"{ResultRule}: over 30")));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task AddResultComparisonAsync(Stand s, Stand other, int tolerance, bool onOneSheet = true)
    {
        var map = $$"""{"left":"{{s.Calculated[0].Code}}","right":"{{other.ValueColumn}}","tolerance":"{{tolerance}}","severity":"Block"}""";

        // The code of a relation is unique in the whole database, which the tests of the class share.
        var relation = new TableRelationDef(
            EcrCode.Create($"{ResultRule}_{s.Document.TableDefId}"), s.Document.TableDefId, other.Document.TableDefId, TableRelationKind.Check, "{}");
        relation.Update(s.Document.TableDefId, other.Document.TableDefId, TableRelationKind.Check, "{}", map, 0, true);
        await using var db = s.Builder.CreateContext();

        // A published version keeps its tables where they are: a draft for the move.
        if (onOneSheet)
        {
            await MoveAsync().ConfigureAwait(false);
        }

        db.TableRelations.Add(relation);
        await db.SaveChangesAsync().ConfigureAwait(false);

        async Task MoveAsync()
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {s.Document.TemplateVersionId};").ConfigureAwait(false);
            await db.TableDefs.Where(t => t.Id == other.Document.TableDefId)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.SheetDefId, s.Document.SheetDefId).SetProperty(t => t.Ordinal, 90)).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Published} WHERE Id = {s.Document.TemplateVersionId};").ConfigureAwait(false);
        }
    }
}
