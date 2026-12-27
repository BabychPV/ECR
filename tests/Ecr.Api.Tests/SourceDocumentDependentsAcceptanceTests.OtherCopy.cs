// tests/Ecr.Api.Tests/SourceDocumentDependentsAcceptanceTests.OtherCopy.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number of a month column is kept in the copy of January: the copy of the month itself is empty, so the month reads January's. A person
/// changes January's copy. The month that shows the number has to be calculated again.
/// </summary>
public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    [Theory]
    [InlineData(TemplateLayout.PerMonthCopies)]
    [InlineData(TemplateLayout.YearWithMonthColumns)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "source-other-copy-changed")]
    public async Task A_month_that_reads_the_January_copy_of_a_source_follows_its_change(TemplateLayout layout)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var instanceId = await JanuaryPageAsync(s, layout).ConfigureAwait(true);

        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

            await PatchCopyAsync(app, client, s, instanceId, JanuaryKey, 1m).ConfigureAwait(true);
            await using var db = s.Builder.CreateContext();
            await SettledAsync(db, s).ConfigureAwait(true);
            await CalculateByHandAsync(app, s).ConfigureAwait(true);
            await SettledAsync(db, s).ConfigureAwait(true);
            var before = await ShownInConsumerAsync(db, s).ConfigureAwait(true);
            Assert.True(before == 1m, $"The set-up is not the case: October should read 1 and shows {Text(before)}. {app.ErrorsText}");

            await PatchCopyAsync(app, client, s, instanceId, JanuaryKey, 2m).ConfigureAwait(true);
            await SettledAsync(db, s).ConfigureAwait(true);
            var after = await ShownInConsumerAsync(db, s).ConfigureAwait(true);
            var (marked, marks) = await MarksOfConsumerAsync(app, client, s).ConfigureAwait(true);

            await CalculateByHandAsync(app, s).ConfigureAwait(true);
            await SettledAsync(db, s).ConfigureAwait(true);
            var byHand = await ShownInConsumerAsync(db, s).ConfigureAwait(true);

            var story = $"Layout {layout}: the person changed the October number on the January page of the source from 1 to 2. October of the document "
                + $"that reads it shows {Text(after)}; a calculation by hand gives {Text(byHand)}. What says that {Text(after)} is out of date: {marks}.";
            Assert.True(after == 2m || marked, $"{story} Nothing does. {app.ErrorsText}");
            Assert.True(after == 2m, $"{story} {app.ErrorsText}");
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.Source.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// October of the reading document is approved: its number stays, whatever happens to the source, and the document says that the source has
    /// changed since.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "source-other-copy-changed")]
    public async Task An_approved_month_that_reads_the_January_copy_keeps_its_number_and_is_marked()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var instanceId = await JanuaryPageAsync(s, TemplateLayout.PerMonthCopies).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PatchCopyAsync(app, client, s, instanceId, JanuaryKey, 1m).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        await SettledAsync(db, s).ConfigureAwait(true);
        await CalculateByHandAsync(app, s).ConfigureAwait(true);
        await SettledAsync(db, s).ConfigureAwait(true);
        var before = await ShownInConsumerAsync(db, s).ConfigureAwait(true);
        Assert.True(before == 1m, $"The set-up is not the case: October should read 1 and shows {Text(before)}. {app.ErrorsText}");

        var approval = new ApprovalState(s.Consumer.DocumentId, s.Consumer.SheetDefId, PeriodKeyValue);
        approval.Submit(userId: 1, DateTime.UtcNow);
        approval.Approve(userId: 1, DateTime.UtcNow);
        db.ApprovalStates.Add(approval);
        await db.SaveChangesAsync().ConfigureAwait(true);
        var early = await PanelAsync(app, client, s).ConfigureAwait(true);
        Assert.DoesNotContain(ISourceIssueReader.SourceChangedAfterApproval, early);

        await PatchCopyAsync(app, client, s, instanceId, JanuaryKey, 2m).ConfigureAwait(true);
        await SettledAsync(db, s).ConfigureAwait(true);

        // The panel has a short memory: it is asked for ten seconds.
        var until = DateTime.UtcNow.AddSeconds(10);
        var kinds = await PanelAsync(app, client, s).ConfigureAwait(true);
        while (!kinds.Contains(ISourceIssueReader.SourceChangedAfterApproval) && DateTime.UtcNow < until)
        {
            await Task.Delay(500).ConfigureAwait(true);
            kinds = await PanelAsync(app, client, s).ConfigureAwait(true);
        }

        Assert.Equal(1m, await ShownInConsumerAsync(db, s).ConfigureAwait(true));
        Assert.True(
            kinds.Contains(ISourceIssueReader.SourceChangedAfterApproval),
            $"The approved October keeps 1, the January page of the source holds 2, and the panel does not say so: [{string.Join(", ", kinds)}]. {app.ErrorsText}");
    }

    /// <summary>
    /// A template with a page for each month: the number of October stands on the page of January and on the page of October, and they differ.
    /// The document that reads October should get the one that the page of October shows, whichever was written last.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "source-two-copies-differ")]
    public async Task October_on_two_pages_is_read_from_the_page_of_October(bool januaryLast)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var january = await JanuaryPageAsync(s, TemplateLayout.PerMonthCopies).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        foreach (var onJanuary in new[] { !januaryLast, januaryLast })
        {
            await (onJanuary
                ? PatchCopyAsync(app, client, s, january, JanuaryKey, 1m)
                : PatchCopyAsync(app, client, s, s.SourceInstanceId, PeriodKeyValue, 2m)).ConfigureAwait(true);
        }

        await using var db = s.Builder.CreateContext();
        await SettledAsync(db, s).ConfigureAwait(true);
        await CalculateByHandAsync(app, s).ConfigureAwait(true);
        await SettledAsync(db, s).ConfigureAwait(true);

        var read = await ShownInConsumerAsync(db, s).ConfigureAwait(true);
        var onOctober = await ShownInSourceAsync(app, client, s, s.SourceInstanceId).ConfigureAwait(true);
        var onJanuaryPage = await ShownInSourceAsync(app, client, s, january).ConfigureAwait(true);
        var story = $"The column of October of the source shows {Text(onOctober)} on the page of October and {Text(onJanuaryPage)} on the page of January "
            + $"({(januaryLast ? "January" : "October")} written last). October of the document that reads it gets {Text(read)}. {app.ErrorsText}";
        Assert.True(onOctober == 2m && onJanuaryPage == 1m, $"The set-up is not the case. {story}");
        Assert.True(read == onOctober, story);
    }

    /// <summary>The number of the October column, as the grid of this page of the source gets it.</summary>
    private static async Task<decimal?> ShownInSourceAsync(EcrApiFactory app, HttpClient client, Scenario s, long tableInstanceId)
    {
        using var table = JsonDocument.Parse(await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri($"/api/v1/documents/{s.Source.DocumentId}/tables/{tableInstanceId}", UriKind.Relative)))
            .ConfigureAwait(false));
        var row = table.RootElement.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == s.SourceRowKey);
        return row.GetProperty("cells").TryGetProperty(s.MonthColumnCode, out var cell) && cell.ValueKind != JsonValueKind.Null
            ? decimal.Parse(cell.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>
    /// October of the reading document was approved when October was still read from the page of January. The number that the page of October
    /// has now is another one: that alone neither changes nor marks the approved month. A change of the source after it does.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "source-two-copies-differ")]
    public async Task An_approved_October_keeps_the_number_of_January_until_the_source_changes()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var january = await JanuaryPageAsync(s, TemplateLayout.PerMonthCopies).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PatchCopyAsync(app, client, s, january, JanuaryKey, 1m).ConfigureAwait(true);
        await PatchCopyAsync(app, client, s, s.SourceInstanceId, PeriodKeyValue, 2m).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        await SettledAsync(db, s).ConfigureAwait(true);
        await CalculateByHandAsync(app, s).ConfigureAwait(true);
        await SettledAsync(db, s).ConfigureAwait(true);

        // The number as the version before wrote it.
        var stored = await db.CellValues
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == s.Consumer.RowIds[0] && c.ColumnDefId == s.ConsumerColumnId)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.ValueNumeric, 1m)).ConfigureAwait(true);
        Assert.True(stored == 1, $"The set-up is not the case: October of the reading document has no number. {app.ErrorsText}");
        var approval = new ApprovalState(s.Consumer.DocumentId, s.Consumer.SheetDefId, PeriodKeyValue);
        approval.Submit(userId: 1, DateTime.UtcNow);
        approval.Approve(userId: 1, DateTime.UtcNow);
        db.ApprovalStates.Add(approval);
        await db.SaveChangesAsync().ConfigureAwait(true);

        // A press for the approved month itself is refused; a press for the whole year passes over it.
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => CalculateByHandAsync(app, s)).ConfigureAwait(true);
        Assert.Equal(nameof(RecalculationWriteDenial.SheetsSubmitted), refused.Details!["denial"]);
        await CalculateByHandAsync(app, s, wholeYear: true).ConfigureAwait(true);
        await SettledAsync(db, s).ConfigureAwait(true);
        Assert.Equal(1m, await ShownInConsumerAsync(db, s).ConfigureAwait(true));
        Assert.DoesNotContain(ISourceIssueReader.SourceChangedAfterApproval, await PanelAsync(app, client, s).ConfigureAwait(true));

        await PatchCopyAsync(app, client, s, s.SourceInstanceId, PeriodKeyValue, 3m).ConfigureAwait(true);
        await SettledAsync(db, s).ConfigureAwait(true);

        // The panel has a short memory: it is asked for ten seconds.
        var until = DateTime.UtcNow.AddSeconds(10);
        var kinds = await PanelAsync(app, client, s).ConfigureAwait(true);
        while (!kinds.Contains(ISourceIssueReader.SourceChangedAfterApproval) && DateTime.UtcNow < until)
        {
            await Task.Delay(500).ConfigureAwait(true);
            kinds = await PanelAsync(app, client, s).ConfigureAwait(true);
        }

        Assert.Equal(1m, await ShownInConsumerAsync(db, s).ConfigureAwait(true));
        Assert.True(
            kinds.Contains(ISourceIssueReader.SourceChangedAfterApproval),
            $"The approved October keeps 1, its page in the source went from 2 to 3, and the panel does not say so: [{string.Join(", ", kinds)}]. {app.ErrorsText}");
    }

    private const int JanuaryKey = (Year * 100) + 1;

    /// <summary>Gives the source a page of January with the same row; the page of October stays empty. Returns the instance of January.</summary>
    private async Task<long> JanuaryPageAsync(Scenario s, TemplateLayout layout)
    {
        long instanceId;
        await using (var db = s.Builder.CreateContext())
        {
            var now = DateTime.UtcNow;
            var tableId = await db.TableInstances.Where(i => i.Id == s.SourceInstanceId).Select(i => i.TableDefId).SingleAsync()
                .ConfigureAwait(false);
            await s.Builder.AddPeriodAsync(s.Source, new PeriodKey(JanuaryKey)).ConfigureAwait(false);
            var loader = new BulkCellLoader(sql.ConnectionString, 1000);
            instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
            var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
            db.TableInstances.Add(new TableInstance(new PeriodKey(JanuaryKey), instanceId, s.Source.DocumentId, tableId, now));
            db.TableRows.Add(new TableRow(new PeriodKey(JanuaryKey), rowId, instanceId, RowKey.Create(s.SourceRowKey), 1, now));
            await db.SaveChangesAsync().ConfigureAwait(false);

            // The project works already: only its new month has to be opened.
            var project = await db.Projects.SingleAsync(p => p.Id == s.Source.ProjectId).ConfigureAwait(false);
            var january = await db.Periods.SingleAsync(p => p.ProjectId == project.Id && p.PeriodKeyValue == JanuaryKey).ConfigureAwait(false);
            january.RecomputeBoundaries(await db.PeriodPolicies.SingleAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false), SiteZone);
            january.AdvanceTo(PeriodState.Open, now);
            await db.SaveChangesAsync().ConfigureAwait(false);
            await db.TemplateVersions.Where(v => v.Id == s.Source.TemplateVersionId)
                .ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, layout)).ConfigureAwait(false);
        }

        return instanceId;
    }

    private static string Text(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "nothing";

    /// <summary>What the list, the card and the cell say about October of the reading document. A cell can only show an error of its formula.</summary>
    private static async Task<(bool Marked, string Text)> MarksOfConsumerAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var document = $"/api/v1/documents/{s.Consumer.DocumentId}";
        using var list = await JsonOfAsync($"/api/v1/documents?limit=200&projectId={s.Source.ProjectId}&periodKey={PeriodKeyValue}").ConfigureAwait(false);
        var row = list.RootElement.GetProperty("items").EnumerateArray().Single(d => d.GetProperty("id").GetInt64() == s.Consumer.DocumentId);
        var inList = IsTrue(row, "resultsStale");

        using var card = await JsonOfAsync($"{document}/calc-status?periodKey={PeriodKeyValue}").ConfigureAwait(false);
        var onCard = IsTrue(card.RootElement, "resultsStale");
        var months = string.Join(", ", card.RootElement.GetProperty("staleMonths").EnumerateArray().Select(m => m.GetProperty("periodKey").GetInt32()));

        using var table = await JsonOfAsync($"{document}/tables/{s.Consumer.TableInstanceId}").ConfigureAwait(false);
        var errors = table.RootElement.TryGetProperty("calcErrors", out var found) && found.ValueKind == JsonValueKind.Object ? found.GetRawText() : "none";

        return (inList || onCard || errors != "none",
            $"in the list - {(inList ? "a mark" : "nothing")}; on the card - {(onCard ? "a mark" : "nothing")}, months out of date [{months}]; "
            + $"at the cells - errors: {errors}");

        async Task<JsonDocument> JsonOfAsync(string path)
            => JsonDocument.Parse(await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(new Uri(path, UriKind.Relative))).ConfigureAwait(false));

        static bool IsTrue(JsonElement of, string name) => of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }

    private static Task<decimal?> ShownInConsumerAsync(EcrDbContext db, Scenario s)
        => db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == s.Consumer.RowIds[0] && c.ColumnDefId == s.ConsumerColumnId)
            .Select(c => c.ValueNumeric)
            .FirstOrDefaultAsync();

    private static async Task CalculateByHandAsync(EcrApiFactory app, Scenario s, bool wholeYear = false)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(
            new RecalculationRequest(s.Source.ProjectId, s.Consumer.DocumentId, wholeYear ? null : PeriodKeyValue, TriggeredByUserId: null,
                Year: wholeYear ? Year : null, ForceFull: true),
            new Silent(), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The October number, written on the page of another month.</summary>
    private static async Task PatchCopyAsync(
        EcrApiFactory app, HttpClient client, Scenario s, long tableInstanceId, int periodKey, decimal value)
    {
        var table = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri($"/api/v1/documents/{s.Source.DocumentId}/tables/{tableInstanceId}", UriKind.Relative)))
            .ConfigureAwait(false);
        var version = JsonDocument.Parse(table).RootElement.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == s.SourceRowKey).GetProperty("rowVersion").GetString();

        // As the page does: a cell of another month of the year is saved only with the value the person saw.
        var cells = new object[]
        {
            new
            {
                columnCode = s.MonthColumnCode,
                value = value.ToString(CultureInfo.InvariantCulture),
                expected = SeenCell.Of(table, s.SourceRowKey, s.MonthColumnCode),
            },
        };
        await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PatchAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Source.DocumentId}/cells", UriKind.Relative),
                    new
                    {
                        tableInstanceId,
                        periodKey,
                        origin = "UserEdit",
                        rows = new[] { new { rowKey = s.SourceRowKey, baseVersion = version, cells } },
                    }))
            .ConfigureAwait(false);
    }

    private sealed class Silent : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
