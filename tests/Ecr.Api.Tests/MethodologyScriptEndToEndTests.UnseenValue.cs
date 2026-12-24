// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.UnseenValue.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A value no calculation has seen, with the automatic recalculation after an edit switched off: nothing is queued, so nothing but the
/// submission itself can tell the person that the numbers don't hold the value.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>What the value waits in front of.</summary>
    public enum Unseen
    {
        /// <summary>The month was calculated, then the value was entered in the sheet itself.</summary>
        AfterCalculation,

        /// <summary>The month was calculated, then the value was entered in another sheet the methodology reads.</summary>
        AfterCalculationInAnotherSheet,

        /// <summary>The month was never calculated: its numbers are empty.</summary>
        NeverCalculated,
    }

    /// <summary>The submission is refused with the reason and what to do.</summary>
    [Theory]
    [InlineData(Unseen.AfterCalculation)]
    [InlineData(Unseen.AfterCalculationInAnotherSheet)]
    [InlineData(Unseen.NeverCalculated)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_value_no_calculation_has_seen_stops_the_submission(Unseen value)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: value != Unseen.NeverCalculated).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, value == Unseen.AfterCalculationInAnotherSheet ? b : s, rowIndex: 0, 30m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);

        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var (status, body) = await WorkflowAsync(author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true })
            .ConfigureAwait(true);

        Assert.True(status == HttpStatusCode.UnprocessableEntity, $"{value}: submitted with {(int)status} {body}");
        Assert.Contains(
            value == Unseen.NeverCalculated ? SubmitBlockChecks.NeverCalculatedMessageKey : SubmitBlockChecks.StaleMethodologyMessageKey,
            body, StringComparison.Ordinal);
    }

    /// <summary>"Check" shows the same refusal; the recalculation it asks for clears it, and the sheet is submitted.</summary>
    /// <param name="noNumbers">
    /// The methodology takes no row of the sheet: the run ends without a number for the document. That is a calculation too, otherwise
    /// such a sheet could never be submitted.
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_month_never_calculated_is_shown_by_the_check_until_it_is_calculated(bool noNumbers)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, u) = await UnseenStandAsync(app, calculate: false, noNumbers).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var sheet = new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true };

        var check = await WorkflowAsync(author, s, "validate", new { periodKey = s.PeriodKey }).ConfigureAwait(true);
        Assert.Contains(SubmitBlockChecks.NeverCalculatedMessageKey, check.Body, StringComparison.Ordinal);
        Assert.Contains(SubmitBlockChecks.NeverCalculatedMessageKey, await StoredCheckAsync(author, s).ConfigureAwait(true), StringComparison.Ordinal);

        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        Assert.Equal(noNumbers ? 0 : 1, (await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Count);

        // The stored check was made before the calculation; the refusal in it is gone without a new check.
        Assert.DoesNotContain(SubmitBlockChecks.NeverCalculatedMessageKey, await StoredCheckAsync(author, s).ConfigureAwait(true), StringComparison.Ordinal);
        var submitted = await WorkflowAsync(author, s, "submit", sheet).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
    }

    /// <summary>What the last calculation did not see although it was made.</summary>
    public enum Overlooked
    {
        /// <summary>It took no row of the sheet; then a row became one it takes.</summary>
        RowTakenAfterACalculationWithoutNumbers,

        /// <summary>It was asked for another sheet only; this one was never calculated.</summary>
        CalculatedForAnotherSheetOnly,

        /// <summary>The same twice: the second one follows a run that wasn't full either.</summary>
        CalculatedTwiceForAnotherSheetOnly,

        /// <summary>This sheet was calculated, then changed; the last calculation was asked for the other sheet only.</summary>
        ChangedBeforeACalculationOfAnotherSheet,
    }

    /// <summary>A calculation of the month is not yet a calculation of what the sheet holds.</summary>
    /// <param name="overlooked">What it did not see.</param>
    [Theory]
    [InlineData(Overlooked.RowTakenAfterACalculationWithoutNumbers)]
    [InlineData(Overlooked.CalculatedForAnotherSheetOnly)]
    [InlineData(Overlooked.CalculatedTwiceForAnotherSheetOnly)]
    [InlineData(Overlooked.ChangedBeforeACalculationOfAnotherSheet)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task What_the_last_calculation_overlooked_stops_the_submission(Overlooked overlooked)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, u) = await UnseenStandAsync(
            app, calculate: overlooked == Overlooked.ChangedBeforeACalculationOfAnotherSheet,
            noNumbers: overlooked == Overlooked.RowTakenAfterACalculationWithoutNumbers).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        switch (overlooked)
        {
            case Overlooked.RowTakenAfterACalculationWithoutNumbers:
                await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
                Assert.Empty(await ResultsAsync(u.Worker, s).ConfigureAwait(true));
                await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 0m, kind: "gas").ConfigureAwait(true);
                break;
            case Overlooked.ChangedBeforeACalculationOfAnotherSheet:
                await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 20m).ConfigureAwait(true);
                goto default;
            default:
                var unread = await AddSheetToDocumentAsync(s, value: 1m).ConfigureAwait(true);
                await RecalculateAsync(app, u.Worker, s, unread.Document.SheetDefId).ConfigureAwait(true);
                if (overlooked == Overlooked.CalculatedTwiceForAnotherSheetOnly)
                {
                    await RecalculateAsync(app, u.Worker, s, unread.Document.SheetDefId).ConfigureAwait(true);
                }

                break;
        }

        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        var numbers = string.Join(", ", await ResultsAsync(u.Worker, s).ConfigureAwait(true));

        var check = await WorkflowAsync(author, s, "validate", new { periodKey = s.PeriodKey }).ConfigureAwait(true);
        var (status, body) = await WorkflowAsync(
            author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);

        var key = overlooked is Overlooked.CalculatedForAnotherSheetOnly or Overlooked.CalculatedTwiceForAnotherSheetOnly
            ? SubmitBlockChecks.NeverCalculatedMessageKey
            : SubmitBlockChecks.StaleMethodologyMessageKey;
        Assert.True(status == HttpStatusCode.UnprocessableEntity, $"submitted with {(int)status} {body}; the numbers: {numbers}");
        Assert.Contains(key, body, StringComparison.Ordinal);
        Assert.Contains(key, check.Body, StringComparison.Ordinal);
        Assert.Contains(key, await StoredCheckAsync(author, s).ConfigureAwait(true), StringComparison.Ordinal);

        await RecalculateAsync(app, u.Worker, s, s.Document.SheetDefId).ConfigureAwait(true);
        var again = await WorkflowAsync(
            author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(again.Status == HttpStatusCode.NoContent, again.Body);
    }

    /// <summary>A calculation asked for a sheet the methodology reads calculates this sheet too: nothing is overlooked, nothing refused.</summary>
    [Theory]
    [InlineData(false, 40)]
    [InlineData(true, 80)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_calculation_of_a_sheet_the_methodology_reads_counts_for_this_one(bool changedBefore, int number)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: changedBefore).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        if (changedBefore)
        {
            await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 20m).ConfigureAwait(true);
        }

        await RecalculateAsync(app, u.Worker, s, b.Document.SheetDefId).ConfigureAwait(true);

        Assert.Equal(number, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        var submitted = await WorkflowAsync(
            author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
    }

    /// <summary>
    /// A sheet changed and calculated stays calculated when another sheet is calculated after it. So does a month whose last runs are from
    /// before the moments of the sheets were recorded: the update stops nobody.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_calculated_sheet_is_submitted_after_a_calculation_of_another_one(bool runsFromBeforeTheUpdate)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var other = await AddSheetToDocumentAsync(s, value: 1m).ConfigureAwait(true);
        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 20m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s, s.Document.SheetDefId).ConfigureAwait(true);
        if (runsFromBeforeTheUpdate)
        {
            await using var db = s.Builder.CreateContext();
            Assert.True(await db.Database.ExecuteSqlAsync($"""
                UPDATE calc.CalculationRun
                   SET ModulesProfileJson = JSON_MODIFY(JSON_MODIFY(ModulesProfileJson, '$.sheets', NULL), '$.inputsScope', NULL), FullAsOfUtc = NULL
                 WHERE DocumentId = {s.Document.DocumentId} AND Status = N'Current'
                """).ConfigureAwait(true) > 0);
        }

        await RecalculateAsync(app, u.Worker, s, other.Document.SheetDefId).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s, other.Document.SheetDefId).ConfigureAwait(true);

        Assert.Equal(80m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        var submitted = await WorkflowAsync(
            author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
    }

    /// <summary>
    /// The automatic recalculation after an edit is on: a calculation of another sheet started before it doesn't make it unnecessary, else
    /// a person who may not recalculate has nobody to clear the refusal.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task The_calculation_after_an_edit_is_not_skipped_for_one_of_another_sheet()
    {
        using var app = new EcrApiFactory(sql);
        var (s, _, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var author = await SignInAsync(app, [], s, GrantLevel.Submit).ConfigureAwait(true);
        var unread = await AddSheetToDocumentAsync(s, value: 1m).ConfigureAwait(true);

        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 20m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s, unread.Document.SheetDefId).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        Assert.Equal(80m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        var submitted = await SubmitAsync(author, s).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
    }

    /// <summary>The methodology reads the result of another one, and only its own sheet was calculated after the inputs of that one changed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_result_read_from_a_sheet_not_calculated_since_its_change_stops_the_submission()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await ChainStandAsync(app, sourceReadsReader: false).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);

        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 5m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s, s.Document.SheetDefId).ConfigureAwait(true);
        var numbers = string.Join(", ", await ResultsAsync(u.Worker, s).ConfigureAwait(true));
        await WorkflowAsync(author, s, "validate", new { periodKey = s.PeriodKey }).ConfigureAwait(true);
        var (status, body) = await SubmitAsync(author, s).ConfigureAwait(true);

        Assert.True(status == HttpStatusCode.UnprocessableEntity, $"submitted with {(int)status} {body}; the numbers: {numbers}");
        Assert.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, body, StringComparison.Ordinal);
        Assert.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, await StoredCheckAsync(author, s).ConfigureAwait(true), StringComparison.Ordinal);

        // The button of the page calculates the whole document.
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        var again = await SubmitAsync(author, s).ConfigureAwait(true);
        Assert.True(again.Status == HttpStatusCode.NoContent, again.Body);
    }

    /// <summary>The source was calculated longer ago, but nothing it reads has changed since: it stops nobody.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_result_read_from_a_sheet_calculated_before_an_edit_it_does_not_read_stops_nobody()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, u) = await ChainStandAsync(app, sourceReadsReader: false).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);

        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 5m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s, s.Document.SheetDefId).ConfigureAwait(true);

        Assert.Contains(await ResultsAsync(u.Worker, s).ConfigureAwait(true), r => r is { Output: "OUT_A", Value: 45m });
        var submitted = await SubmitAsync(author, s).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
    }

    /// <summary>
    /// The same source is approved: its numbers stay what they were, no calculation will ever change them, so they stop nobody, and "Check"
    /// does not ask for it either.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_result_read_from_an_approved_sheet_stops_nobody()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await ChainStandAsync(app, sourceReadsReader: true).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        await ApprovedMonths.ApproveAsync(sql, s.Document.DocumentId, b.Document.SheetDefId, s.Document.PeriodKey).ConfigureAwait(true);

        await PatchCellAsync(app, u.Worker, s, rowIndex: 0, 5m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await WorkflowAsync(author, s, "validate", new { periodKey = s.PeriodKey }).ConfigureAwait(true);

        Assert.DoesNotContain(SubmitBlockChecks.StaleMethodologyMessageKey, await StoredCheckAsync(author, s).ConfigureAwait(true), StringComparison.Ordinal);
        var submitted = await SubmitAsync(author, s).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
    }

    private static Task<(HttpStatusCode Status, string Body)> SubmitAsync(HttpClient client, Stand s)
        => WorkflowAsync(client, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true });

    /// <summary>Two sheets with a methodology each; the one of the first sheet reads the result of the other, which may read what is entered in the first. The month is calculated.</summary>
    private async Task<(Stand First, Stand Second, Users Users)> ChainStandAsync(EcrApiFactory app, bool sourceReadsReader)
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(false);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(false);
        await using (var db = s.Builder.CreateContext())
        {
            var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(false);
            document.IncludeSheet(s.Document.SheetDefId);
            document.IncludeSheet(b.Document.SheetDefId);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var u = await SignInAllAsync(app, s).ConfigureAwait(false);
        var source = await CreateScriptVersionAsync(u.Author, "CS").ConfigureAwait(false);
        await SaveTextAsync(
            u.Author, source,
            sourceReadsReader
                ? $"rows from {b.TableCode};\ntable Src = {s.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * Sum(Src.{s.ValueColumn});"
                : $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * 10;").ConfigureAwait(false);
        await AddGoldenAsync(u.Author, source, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":40}""").ConfigureAwait(false);
        await PublishAsync(u.Publisher, source).ConfigureAwait(false);
        var reader = await CreateScriptVersionAsync(u.Author, "CR").ConfigureAwait(false);
        await SaveTextAsync(
            u.Author, reader,
            $"rows from {s.TableCode};\ntable Src = {b.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} + Sum(Src.OUT_B);").ConfigureAwait(false);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(false);
        await AddGoldenAsync(u.Author, reader, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":50}""").ConfigureAwait(false);
        await PublishAsync(u.Publisher, reader).ConfigureAwait(false);
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(
                [source.MethodologyId],
                await db.MethodologyDependencies.AsNoTracking().Where(d => d.FromMethodologyId == reader.MethodologyId)
                    .Select(d => d.ToMethodologyId).ToListAsync().ConfigureAwait(false));
        }

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(false);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(false);
        Assert.Contains(await ResultsAsync(u.Worker, s).ConfigureAwait(false), r => r is { Output: "OUT_A", Value: 50m });
        return (s, b, u);
    }

    /// <summary>
    /// A formula of the template doesn't get the result of a methodology: the result isn't stored in the cell. So no number of another
    /// sheet can be made of an old result this way, and the submission has nothing to ask. The formula next to it, which reads what was
    /// entered in the same row, has its number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_template_formula_does_not_get_the_result_of_another_sheet()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);
        int ofEntered, ofResult;
        await using (var db = s.Builder.CreateContext())
        {
            var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(true);
            document.IncludeSheet(s.Document.SheetDefId);
            document.IncludeSheet(b.Document.SheetDefId);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {s.Document.TemplateVersionId};").ConfigureAwait(true);
            var sheet = await db.SheetDefs.Where(x => x.Id == b.Document.SheetDefId).Select(x => x.Code).SingleAsync().ConfigureAwait(true);
            var entered = new ColumnDef(s.Document.TableDefId, EcrCode.Create("F_ENTERED"), Name("entered"), 30, CellDataType.Formula);
            var result = new ColumnDef(s.Document.TableDefId, EcrCode.Create("F_RESULT"), Name("result"), 31, CellDataType.Formula);
            db.ColumnDefs.AddRange(entered, result);
            await db.SaveChangesAsync().ConfigureAwait(true);
            foreach (var (column, read) in new[] { (entered.Id, b.ValueColumn), (result.Id, b.Calculated[0].Code) })
            {
                var formula = new FormulaDef(
                    s.Document.TableDefId, FormulaScope.Column, $"[{sheet}].[{b.TableCode}].[{b.RowKeys[0]}].[{read}] * 2", ExpressionDialect.Template);
                formula.AssignColumn(column);
                db.FormulaDefs.Add(formula);
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Published} WHERE Id = {s.Document.TemplateVersionId};").ConfigureAwait(true);
            (ofEntered, ofResult) = (entered.Id, result.Id);
        }

        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var source = await CreateScriptVersionAsync(u.Author, "CF").ConfigureAwait(true);
        await SaveTextAsync(u.Author, source, $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * 10;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, source, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":40}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, source).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        Assert.Contains(await ResultsAsync(u.Worker, s).ConfigureAwait(true), r => r is { Output: "OUT_B", Value: 40m });
        await using var stored = s.Builder.CreateContext();
        var numbers = await stored.CellValues.AsNoTracking()
            .Where(c => c.TableRowId == s.Document.RowIds[0] && (c.ColumnDefId == ofEntered || c.ColumnDefId == ofResult))
            .ToDictionaryAsync(c => c.ColumnDefId, c => c.ValueNumeric).ConfigureAwait(true);
        Assert.Equal(8m, numbers.GetValueOrDefault(ofEntered));
        Assert.Null(numbers.GetValueOrDefault(ofResult));
    }

    private async Task<Stand> AddSheetToDocumentAsync(Stand s, decimal value)
    {
        var added = await AddSecondSheetAsync(s, value).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(false);
        document.IncludeSheet(added.Document.SheetDefId);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return added;
    }

    /// <summary>A person who may submit and not recalculate is told whom to ask, not to press a button that refuses them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_person_who_may_not_recalculate_is_told_whom_to_ask()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, _) = await UnseenStandAsync(app, calculate: false).ConfigureAwait(true);
        using var author = await SignInAsync(app, [], s, GrantLevel.Submit).ConfigureAwait(true);

        var submitted = await WorkflowAsync(
            author, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, submitted.Status);
        Assert.Contains($"\"{SubmitBlockChecks.NeverCalculatedNoRightMessageKey}\"", submitted.Body, StringComparison.Ordinal);
    }

    /// <summary>A sheet no methodology writes to asks for no calculation.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task A_sheet_without_a_methodology_is_submitted_in_a_month_never_calculated()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, _) = await UnseenStandAsync(app, calculate: false).ConfigureAwait(true);
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);

        var submitted = await WorkflowAsync(author, s, "submit", new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true })
            .ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
    }

    private static async Task<string> StoredCheckAsync(HttpClient client, Stand s)
        => (await JsonAsync(
            await client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/validation?periodKey={s.PeriodKey}", UriKind.Relative)).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false)).GetRawText();

    private EcrApiFactory AppWithoutAutomaticRecalculation()
        => new(sql) { Settings = new Dictionary<string, string> { [EditAutoRecalculation.EnabledKey] = "false" } };

    /// <summary>Two sheets; the methodology writes to the first and reads both: value times the sum of the second.</summary>
    private async Task<(Stand First, Stand Second, Users Users)> UnseenStandAsync(
        EcrApiFactory app, bool calculate, bool noNumbers = false)
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(false);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(false);
        await using (var db = s.Builder.CreateContext())
        {
            if (noNumbers)
            {
                await db.CellValues.Where(c => c.TableRowId == s.Document.RowIds[0] && c.ValueString == "gas")
                    .ExecuteUpdateAsync(x => x.SetProperty(c => c.ValueString, "oil")).ConfigureAwait(false);
            }

            var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(false);
            document.IncludeSheet(s.Document.SheetDefId);
            document.IncludeSheet(b.Document.SheetDefId);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var u = await SignInAllAsync(app, s).ConfigureAwait(false);
        var m = await CreateScriptVersionAsync(u.Author, "U").ConfigureAwait(false);
        await SaveTextAsync(
            u.Author, m,
            $"rows from {s.TableCode} where row.{s.KindColumn} == \"gas\";\ntable Src = {b.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * Sum(Src.{b.ValueColumn});").ConfigureAwait(false);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":40}""").ConfigureAwait(false);
        await PublishAsync(u.Publisher, m).ConfigureAwait(false);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(false);
        if (calculate)
        {
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(false);
            Assert.Equal(40m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(false)).Value);
        }
        else
        {
            Assert.Equal(0, await RunsAsync(s, s.PeriodKey).ConfigureAwait(false));
        }

        return (s, b, u);
    }

    /// <summary>The edit left no calculation behind: the switch is really off.</summary>
    private static async Task NothingQueuedAsync(EcrApiFactory app, Users u, Stand s)
    {
        var runs = await RunsAsync(s, s.PeriodKey).ConfigureAwait(false);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(false);
        Assert.Equal(runs, await RunsAsync(s, s.PeriodKey).ConfigureAwait(false));
    }

    private static async Task<(HttpStatusCode Status, string Body)> WorkflowAsync(HttpClient client, Stand s, string action, object body)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/{action}", UriKind.Relative), body).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }
}
