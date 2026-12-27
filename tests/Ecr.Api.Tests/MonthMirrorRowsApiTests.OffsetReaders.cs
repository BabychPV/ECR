// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.OffsetReaders.cs
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A formula reads a column with <c>[Period:-1]</c>, and the column is kept once a year: by the layout of the version, or by the setting
/// <c>Collection:MonthColumnRouting</c>. The page of the month before shows the value of the month that keeps it, so every later month reads that value.
/// </summary>
public sealed partial class MonthMirrorMovedFormulaTests
{
    private const string OffsetColumn = "PREV";

    /// <summary>
    /// Every month from February on holds 5, taken from the month that keeps it. A page gets 7 instead, and the jobs of the edit run to their end: every
    /// month from February on holds 7, also the month whose page was edited.
    /// </summary>
    /// <param name="layout">With a page per month the formula is in one column of every month; in a year each month has a column of its own.</param>
    /// <param name="setting"><c>Collection:MonthColumnRouting</c>.</param>
    /// <param name="column">A column of no month, kept in January, or the one of March.</param>
    /// <param name="page">The month whose page is edited.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "offset-reads-column-of-year")]
    [InlineData(TemplateLayout.YearWithMonthColumns, false, "PLAIN", 1)]
    [InlineData(TemplateLayout.YearWithMonthColumns, true, "PLAIN", 1)]
    [InlineData(TemplateLayout.PerMonthCopies, true, "PLAIN", 1)]
    [InlineData(TemplateLayout.PerMonthCopies, true, "PLAIN", 10)]
    [InlineData(TemplateLayout.YearWithMonthColumns, false, "M3", 1)]
    [InlineData(TemplateLayout.YearWithMonthColumns, true, "M3", 1)]
    [InlineData(TemplateLayout.PerMonthCopies, true, "M3", 1)]
    [InlineData(TemplateLayout.PerMonthCopies, true, "M3", 3)]
    public async Task An_edit_calculates_every_month_that_reads_the_column_through_the_month_before(
        TemplateLayout layout, bool setting, string column, int page)
    {
        var seen = await EditReadThroughTheMonthBeforeAsync(layout, setting, column, approved: null, page).ConfigureAwait(true);

        Assert.True(seen.Status == HttpStatusCode.OK, seen.Text);
        Assert.True(Enumerable.Range(2, 11).All(m => seen.Numbers[m] == 7m), seen.Text);
    }

    /// <summary>
    /// The same with an approved month among the readers. Its number stays. Either the edit is refused and nothing changes, or the open months get the new
    /// number and the approved one is told out of date.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "offset-reads-column-of-year")]
    [InlineData(TemplateLayout.YearWithMonthColumns, false, "PLAIN")]
    [InlineData(TemplateLayout.PerMonthCopies, true, "PLAIN")]
    [InlineData(TemplateLayout.YearWithMonthColumns, false, "M3")]
    [InlineData(TemplateLayout.PerMonthCopies, true, "M3")]
    public async Task An_approved_month_that_reads_the_column_through_the_month_before_keeps_its_number(
        TemplateLayout layout, bool setting, string column)
    {
        const int May = 5;
        var seen = await EditReadThroughTheMonthBeforeAsync(layout, setting, column, approved: May).ConfigureAwait(true);

        Assert.True(seen.Numbers[May] == 5m, seen.Text);
        if (seen.Status == HttpStatusCode.Forbidden)
        {
            Assert.True(Enumerable.Range(2, 11).All(m => seen.Numbers[m] == 5m), seen.Text);
            return;
        }

        Assert.True(seen.Status == HttpStatusCode.OK, seen.Text);
        Assert.True(Enumerable.Range(2, 11).Where(m => m != May).All(m => seen.Numbers[m] == 7m), seen.Text);
        Assert.True(seen.OutOfDate.Contains(May), seen.Text);
    }

    /// <param name="Status">Answer to the edit.</param>
    /// <param name="Numbers">What each month holds after the jobs.</param>
    /// <param name="OutOfDate">The months the page calls out of date.</param>
    /// <param name="Text">All of it, for the message of a failure.</param>
    private sealed record OffsetSeen(HttpStatusCode Status, Dictionary<int, decimal?> Numbers, IReadOnlySet<int> OutOfDate, string Text);

    private async Task<OffsetSeen> EditReadThroughTheMonthBeforeAsync(TemplateLayout layout, bool setting, string column, int? approved, int on = 1)
    {
        var ofYear = layout == TemplateLayout.YearWithMonthColumns;
        var s = await ArrangeAsync(instanceMonths: Enumerable.Range(1, 12)).ConfigureAwait(false);
        try
        {
            await AddReadersOfTheMonthBeforeAsync(s, ofYear, column).ConfigureAwait(false);
            await PutAsync(s, column == "PLAIN" ? Jan : 202603, s.RowKey, column, 5m).ConfigureAwait(false);
            await MayCalculateAsync(s).ConfigureAwait(false);
            await using (var db = s.Builder.CreateContext())
            {
                await db.TemplateVersions.Where(v => v.Id == s.Doc.TemplateVersionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, layout)).ConfigureAwait(false);
            }

            var (app, client) = await BootAsync(s, setting).ConfigureAwait(false);
            using var _ = app;
            using var __ = client;

            // A person calculates the whole project: this is where the value of every month comes from.
            await AskForCalculationAsync(s, app, client, "project").ConfigureAwait(false);
            await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(false);
            var before = await OffsetNumbersAsync(s, ofYear).ConfigureAwait(false);
            Assert.True(
                Enumerable.Range(2, 11).All(m => before[m] == 5m),
                $"The calculation of the project has to give 5 to every month from February on: {Line(before)}\n{await StateAsync(s).ConfigureAwait(false)}"
                + $"\n{app.ErrorsText}");
            if (approved is { } month)
            {
                await ApproveNowAsync(s, month).ConfigureAwait(false);
            }

            using var edit = await PatchAsync(client, s, 202600 + on, s.RowKey, (column, 7m)).ConfigureAwait(false);
            var answer = await edit.Content.ReadAsStringAsync().ConfigureAwait(false);

            // Until every month has another number, or fifteen quiet seconds after the last job of the document: a job may ask for the next one.
            var after = await OffsetNumbersAsync(s, ofYear).ConfigureAwait(false);
            var quiet = 0;
            for (var i = 0; i < 600 && quiet < 75 && !Enumerable.Range(2, 11).All(m => after[m] == 7m); i++)
            {
                quiet = await NothingRunsAsync(s).ConfigureAwait(false) ? quiet + 1 : 0;
                await Task.Delay(200).ConfigureAwait(false);
                after = await OffsetNumbersAsync(s, ofYear).ConfigureAwait(false);
            }

            var (outOfDate, page) = await OffsetPageAsync(client, s).ConfigureAwait(false);
            var state = await StateAsync(s).ConfigureAwait(false);
            await AskForCalculationAsync(s, app, client, "project").ConfigureAwait(false);
            await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(false);
            var pressed = await OffsetNumbersAsync(s, ofYear).ConfigureAwait(false);

            var text = $"""
                {layout}, setting {setting}, [Period:-1].{column}, 5 becomes 7 on the page of month {on}{(approved is { } a ? $", month {a} is approved" : string.Empty)}.
                The edit answered {(int)edit.StatusCode}: {(edit.IsSuccessStatusCode ? "saved" : answer)}
                After its jobs the months hold: {Line(after)}
                Out of date by the page: {(outOfDate.Count == 0 ? "no month" : string.Join(", ", outOfDate.Order()))}
                {page}
                After another calculation of the project: {Line(pressed)}
                {state}
                server: {app.ErrorsText}
                """;
            output.WriteLine(text);
            return new OffsetSeen(edit.StatusCode, after, outOfDate, text);
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]).ConfigureAwait(false);
        }

        static string Line(Dictionary<int, decimal?> numbers)
            => string.Join(", ", numbers.Select(n => string.Create(CultureInfo.InvariantCulture, $"{n.Key}: {(n.Value is { } v ? $"{v:0.##}" : "none")}")));
    }

    /// <summary>In a year a calculated column for each month from February on, otherwise one column; the formula is the value of the month before.</summary>
    private static async Task AddReadersOfTheMonthBeforeAsync(Scenario s, bool ofYear, string column)
    {
        await using var db = s.Builder.CreateContext();
        foreach (var month in ofYear ? Enumerable.Range(2, 11) : [0])
        {
            var code = OffsetCode(month);
            var added = new ColumnDef(
                s.Doc.TableDefId, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), 100 + month,
                CellDataType.Formula);
            if (month > 0)
            {
                added.SetMonth(true, (byte)month);
            }

            db.ColumnDefs.Add(added);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var formula = new FormulaDef(
                s.Doc.TableDefId, FormulaScope.Column, $"[Period:-1].[{s.ColumnCodes[column]}]", ExpressionDialect.Template);
            formula.AssignColumn(added.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 3, s.Doc.TableDefId, rowKey: null, s.ColumnIds[column], filterJson: null, periodOffset: -1, sortOrder: 0));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }

    private static string OffsetCode(int month)
        => month == 0 ? OffsetColumn : string.Create(CultureInfo.InvariantCulture, $"{OffsetColumn}_M{month:00}");

    /// <summary>The stored number of each month, in the column of the month or in the page of the month.</summary>
    private static async Task<Dictionary<int, decimal?>> OffsetNumbersAsync(Scenario s, bool ofYear)
    {
        var numbers = new Dictionary<int, decimal?>();
        var ofPages = ofYear ? [] : await CalculatedAsync(s, OffsetCode(0)).ConfigureAwait(false);
        foreach (var month in Enumerable.Range(2, 11))
        {
            var cells = ofYear ? await CalculatedAsync(s, OffsetCode(month)).ConfigureAwait(false) : ofPages;
            numbers[month] = cells.Where(c => c.Period == 202600 + month && c.Row == s.RowKey).Select(c => c.Value).SingleOrDefault();
        }

        return numbers;
    }

    /// <summary>What a person sees in each month: the state of the calculation, the marks of the card, the list of issues.</summary>
    private static async Task<(HashSet<int> OutOfDate, string Text)> OffsetPageAsync(HttpClient client, Scenario s)
    {
        var outOfDate = new HashSet<int>();
        var text = new StringBuilder();
        foreach (var month in Enumerable.Range(1, 12))
        {
            var period = 202600 + month;
            using var status = JsonDocument.Parse(
                await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}/calc-status?periodKey={period}").ConfigureAwait(false));
            var stale = status.RootElement.GetProperty("staleMonths");
            outOfDate.UnionWith(stale.EnumerateArray().Select(m => m.GetProperty("periodKey").GetInt32() % 100));

            using var card = JsonDocument.Parse(
                await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}?periodKey={period}").ConfigureAwait(false));
            var marks = card.RootElement.GetProperty("sheets").EnumerateArray()
                .Select(x => $"{x.GetProperty("recalculatedAfterSubmission")}/{x.GetProperty("recalculatedAfterInputClosed")}");
            var issues = await ReadAsync(
                client, $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={period}").ConfigureAwait(false);
            text.AppendLine(CultureInfo.InvariantCulture,
                $"  month {month}: resultsStale {status.RootElement.GetProperty("resultsStale")}, staleMonths {stale}, "
                + $"recalculated after submission/closing {string.Join(", ", marks)}, issues {issues}");
        }

        return (outOfDate, text.ToString());
    }
}
