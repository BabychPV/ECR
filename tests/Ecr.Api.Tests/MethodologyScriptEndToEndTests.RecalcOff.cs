// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.RecalcOff.cs
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-common-column-freshness: a formula and a methodology read the same input, no recalculation follows its edit. Numbers that don't hold
/// the input are not submitted, and the card, the list and "Check" say so, wherever in the document the input is kept.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>Where the input lies.</summary>
    public enum InputPlace
    {
        /// <summary>A page per month: the input is in the month that is submitted.</summary>
        PageOfTheMonth,

        /// <summary>A year with month columns: the input is a common column kept in January, November is submitted.</summary>
        CommonColumnOfTheYear,
    }

    /// <summary>Why no recalculation follows the edit.</summary>
    public enum NoRecalculation
    {
        /// <summary>The setting is off.</summary>
        SwitchedOff,

        /// <summary>The setting is on, the document has more rows than its limit.</summary>
        DocumentTooLarge,

        /// <summary>None: the recalculation follows.</summary>
        Follows,
    }

    private sealed record InputWorld(Stand Edited, Stand Month, int FormulaColumnId, string FormulaCode);

    [Theory]
    [InlineData(InputPlace.PageOfTheMonth, NoRecalculation.SwitchedOff)]
    [InlineData(InputPlace.PageOfTheMonth, NoRecalculation.DocumentTooLarge)]
    [InlineData(InputPlace.CommonColumnOfTheYear, NoRecalculation.SwitchedOff)]
    [InlineData(InputPlace.CommonColumnOfTheYear, NoRecalculation.DocumentTooLarge)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-freshness")]
    public async Task An_edit_without_recalculation_stops_the_submission(InputPlace place, NoRecalculation why)
        => await OnWorldAsync(place, why, async (app, w, u) =>
        {
            using var author = await SignInAsync(app, ["Document.View"], w.Month, GrantLevel.Submit).ConfigureAwait(false);
            await EditInputAsync(app, u, w).ConfigureAwait(false);

            var seen = await SeenAsync(u, w).ConfigureAwait(false);
            var check = await WorkflowAsync(author, w.Month, "validate", new { periodKey = w.Month.PeriodKey }).ConfigureAwait(false);
            var submitted = await SubmitMonthAsync(author, w).ConfigureAwait(false);
            var shown = await CardAndListAsync(app, u, w).ConfigureAwait(false);

            Assert.True(
                shown is { Card: true, List: true }
                && seen.EndsWith("marked out of date: True", StringComparison.Ordinal)
                && check.Body.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal)
                && submitted.Status == HttpStatusCode.UnprocessableEntity
                && submitted.Body.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal),
                $"{place}, {why}: input 30, right are formula 60 and methodology 90. Shown: {seen}, {shown}. Check names it: "
                + $"{check.Body.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal)}. "
                + $"Submit: {(int)submitted.Status} {submitted.Body}");
        }).ConfigureAwait(true);

    /// <summary>The control: after the recalculation of the month nothing is marked and the submission is taken.</summary>
    [Theory]
    [InlineData(InputPlace.PageOfTheMonth)]
    [InlineData(InputPlace.CommonColumnOfTheYear)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-freshness")]
    public async Task After_the_recalculation_the_month_is_submitted_with_the_right_numbers(InputPlace place)
        => await OnWorldAsync(place, NoRecalculation.SwitchedOff, async (app, w, u) =>
        {
            using var author = await SignInAsync(app, ["Document.View"], w.Month, GrantLevel.Submit).ConfigureAwait(false);
            await EditInputAsync(app, u, w).ConfigureAwait(false);
            await RecalculateAsync(app, u.Worker, w.Month).ConfigureAwait(false);
            await SettleAsync(app, w).ConfigureAwait(false);

            Assert.Equal("formula 60, methodology 90, marked out of date: False", await SeenAsync(u, w).ConfigureAwait(false));
            Assert.Equal((false, false), await CardAndListAsync(app, u, w).ConfigureAwait(false));
            var submitted = await SubmitMonthAsync(author, w).ConfigureAwait(false);
            Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
        }).ConfigureAwait(true);

    /// <summary>With the automatic recalculation on, its run takes the mark away: nothing is left for a person to do.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-freshness")]
    public async Task The_automatic_recalculation_takes_the_mark_away()
        => await OnWorldAsync(InputPlace.CommonColumnOfTheYear, NoRecalculation.Follows, async (app, w, u) =>
        {
            await PatchCellAsync(app, u.Worker, w.Edited, rowIndex: 0, 30m).ConfigureAwait(false);

            var seen = string.Empty;
            for (var deadline = DateTime.UtcNow.AddMinutes(2); DateTime.UtcNow < deadline; await Task.Delay(500).ConfigureAwait(false))
            {
                await SettleAsync(app, w).ConfigureAwait(false);
                seen = await SeenAsync(u, w).ConfigureAwait(false);
                if (seen == "formula 60, methodology 90, marked out of date: False")
                {
                    break;
                }
            }

            Assert.Equal("formula 60, methodology 90, marked out of date: False", seen);
            Assert.Equal((false, false), await CardAndListAsync(app, u, w).ConfigureAwait(false));
        }).ConfigureAwait(true);

    /// <summary>The common column is changed while the later month lies submitted: whoever approves it sees the mark.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-freshness")]
    public async Task An_edit_after_the_submission_marks_the_submitted_month()
        => await OnWorldAsync(InputPlace.CommonColumnOfTheYear, NoRecalculation.SwitchedOff, async (app, w, u) =>
        {
            using var author = await SignInAsync(app, ["Document.View"], w.Month, GrantLevel.Submit).ConfigureAwait(false);
            var submitted = await SubmitMonthAsync(author, w).ConfigureAwait(false);
            Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");

            using var approver = await SignInAsync(app, ["Document.View", "Calculation.View"], w.Month, GrantLevel.Approve).ConfigureAwait(false);
            await EditInputAsync(app, u with { Worker = approver }, w).ConfigureAwait(false);
            Assert.EndsWith("marked out of date: True", await SeenAsync(u, w).ConfigureAwait(false), StringComparison.Ordinal);
        }).ConfigureAwait(true);

    /// <summary>Whether the card of the month and its line in the list say that the results are out of date.</summary>
    private static async Task<(bool Card, bool List)> CardAndListAsync(EcrApiFactory app, Users u, InputWorld w)
    {
        _ = app;
        var id = w.Month.Document.DocumentId.ToString(CultureInfo.InvariantCulture);
        var month = w.Month.PeriodKey.ToString(CultureInfo.InvariantCulture);
        var project = w.Month.Document.ProjectId.ToString(CultureInfo.InvariantCulture);
        var card = JsonDocument.Parse(await u.Worker.GetStringAsync(
            new Uri($"/api/v1/documents/{id}?periodKey={month}", UriKind.Relative)).ConfigureAwait(false)).RootElement;
        var list = JsonDocument.Parse(await u.Worker.GetStringAsync(
            new Uri($"/api/v1/documents?projectId={project}&periodKey={month}&limit=50", UriKind.Relative)).ConfigureAwait(false)).RootElement;
        var line = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == w.Month.Document.DocumentId);
        return (card.GetProperty("resultsStale").GetBoolean(), line.GetProperty("resultsStale").GetBoolean());
    }

    private async Task OnWorldAsync(InputPlace place, NoRecalculation why, Func<EcrApiFactory, InputWorld, Users, Task> act)
    {
        var w = place == InputPlace.PageOfTheMonth
            ? await PageWorldAsync().ConfigureAwait(false)
            : await YearWorldAsync().ConfigureAwait(false);
        try
        {
            using var app = new EcrApiFactory(sql)
            {
                Settings = new Dictionary<string, string>
                {
                    [EditAutoRecalculation.EnabledKey] = why == NoRecalculation.SwitchedOff ? "false" : "true",
                    [EditAutoRecalculation.MaxRowsKey] = why == NoRecalculation.DocumentTooLarge ? "1" : "100000",
                },
            };
            var u = await SignInAllAsync(app, w.Month).ConfigureAwait(false);
            var m = await CreateScriptVersionAsync(u.Author, "O").ConfigureAwait(false);
            await SaveTextAsync(
                u.Author, m,
                $"rows from {w.Month.TableCode} where row.{w.Month.KindColumn} == \"gas\";\noutput OUT_A : t = row.{w.Month.ValueColumn} * 3;").ConfigureAwait(false);
            await AddGoldenAsync(u.Author, m, w.Month, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":30}""").ConfigureAwait(false);
            await PublishAsync(u.Publisher, m).ConfigureAwait(false);
            await SettleAsync(app, w).ConfigureAwait(false);
            await RecalculateAsync(app, u.Worker, w.Month).ConfigureAwait(false);
            await SettleAsync(app, w).ConfigureAwait(false);
            Assert.Equal("formula 20, methodology 30, marked out of date: False", await SeenAsync(u, w).ConfigureAwait(false));

            await act(app, w, u).ConfigureAwait(false);
        }
        finally
        {
            await using var db = w.Month.Builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [w.Month.Document.TemplateVersionId]).ConfigureAwait(false);
        }
    }

    /// <summary>The input 10 becomes 30; no calculation of a methodology follows.</summary>
    private static async Task EditInputAsync(EcrApiFactory app, Users u, InputWorld w)
    {
        var runs = await RunsAsync(w.Month, w.Month.PeriodKey).ConfigureAwait(false);
        await PatchCellAsync(app, u.Worker, w.Edited, rowIndex: 0, 30m).ConfigureAwait(false);
        await SettleAsync(app, w).ConfigureAwait(false);
        Assert.Equal(runs, await RunsAsync(w.Month, w.Month.PeriodKey).ConfigureAwait(false));
    }

    private static async Task SettleAsync(EcrApiFactory app, InputWorld w)
    {
        foreach (var month in new[] { w.Edited.PeriodKey, w.Month.PeriodKey }.Distinct())
        {
            await DocumentRecalculationWait.UntilSettledAsync(app, w.Month.Document.DocumentId, month).ConfigureAwait(false);
        }
    }

    private static async Task<string> SeenAsync(Users u, InputWorld w)
    {
        var results = await ResultsAsync(u.Worker, w.Month).ConfigureAwait(false);
        return $"formula {Text(await SliceValueAsync(u.Worker, w.Month, 0, w.FormulaCode).ConfigureAwait(false))}, "
               + $"methodology {Text(await SliceValueAsync(u.Worker, w.Month, 0, "OUT_A").ConfigureAwait(false))}, "
               + $"marked out of date: {results.Exists(r => r.Stale)}";
    }

    private static Task<(HttpStatusCode Status, string Body)> SubmitMonthAsync(HttpClient author, InputWorld w)
        => WorkflowAsync(
            author, w.Month, "submit",
            new { sheetDefId = w.Month.Document.SheetDefId, periodKey = w.Month.PeriodKey, acknowledgeWarnings = true });

    private static string Text(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "none";

    private async Task<InputWorld> PageWorldAsync()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m), ("oil", 7m)]).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(false);
        var column = s.Document.ColumnDefIds[2];
        await AddDoublingFormulaAsync(s.Builder, s.Document, s.ValueColumn, column).ConfigureAwait(false);
        var code = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        return new InputWorld(s, s, column, code);
    }

    /// <summary>January keeps the kind and the value; November has its formula column and its calculated column.</summary>
    private async Task<InputWorld> YearWorldAsync()
    {
        const int january = 209901;
        const int november = 209911;
        var now = DateTime.UtcNow;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            january, columnCount: 2, rowCount: 2, rowMode: TableRowMode.Fixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);
        var instance = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(november)).ConfigureAwait(false);
        await IncludeSheetAsync(builder, doc).ConfigureAwait(false);

        await using var db = builder.CreateContext();
        var calculated = new ColumnDef(doc.TableDefId, EcrCode.Create("OUT_A"), Name("OUT_A"), 40, CellDataType.Calculated);
        calculated.SetMonth(true, 11);
        db.ColumnDefs.Add(calculated);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var codes = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId)
            .ToDictionaryAsync(c => c.Id, c => c.Code).ConfigureAwait(false);
        var formulaColumn = doc.MonthColumnDefIds[10];
        await AddDoublingFormulaAsync(builder, doc, codes[doc.ColumnDefIds[1]], formulaColumn).ConfigureAwait(false);

        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
        await db.Entry(version).ReloadAsync().ConfigureAwait(false);
        if (version.Status != TemplateVersionStatus.Published)
        {
            version.Publish(1, now);
        }

        var project = await db.Projects.SingleAsync(p => p.Id == doc.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.SingleAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync().ConfigureAwait(false))
        {
            period.RecomputeBoundaries(policy, SiteZone);
            period.AdvanceTo(PeriodState.Open, now);
        }

        foreach (var (row, kind, value) in new[] { (0, "gas", 10m), (1, "oil", 7m) })
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(doc.PeriodKey, doc.RowIds[row], doc.ColumnDefIds[0]), doc.TableDefId, new CellValueData { ValueString = kind }));
            db.CellValues.Add(new CellValue(
                new CellAddress(doc.PeriodKey, doc.RowIds[row], doc.ColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = value }));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns)).ConfigureAwait(false);

        var tableCode = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var kindCode = codes[doc.ColumnDefIds[0]];
        var edited = new Stand(
            builder, doc, january, tableCode, kindCode, codes[doc.ColumnDefIds[1]], kindCode, instance.RowKeys, [(calculated.Id, calculated.Code)]);
        var month = edited with
        {
            PeriodKey = november,
            Document = doc with { PeriodKey = new PeriodKey(november), TableInstanceId = instance.TableInstanceId, RowIds = instance.RowIds },
        };
        return new InputWorld(edited, month, formulaColumn, codes[formulaColumn]);
    }

    private static async Task IncludeSheetAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        await using var db = builder.CreateContext();
        var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == doc.DocumentId).ConfigureAwait(false);
        document.IncludeSheet(doc.SheetDefId);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The column = the input * 2, with its edge in the graph of the version.</summary>
    private static async Task AddDoublingFormulaAsync(TestDocumentBuilder builder, TestDocument doc, string inputCode, int columnId)
    {
        await using var db = builder.CreateContext();
        var status = await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId).Select(v => v.Status).SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {doc.TemplateVersionId};").ConfigureAwait(false);
        var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, $"[{inputCode}] * 2", ExpressionDialect.Template);
        formula.AssignColumn(columnId);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, doc.TableDefId, rowKey: null, doc.ColumnDefIds[1], filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)status} WHERE Id = {doc.TemplateVersionId};").ConfigureAwait(false);
    }
}
