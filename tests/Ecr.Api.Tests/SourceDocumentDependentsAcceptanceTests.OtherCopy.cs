// tests/Ecr.Api.Tests/SourceDocumentDependentsAcceptanceTests.OtherCopy.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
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
        const int januaryKey = (Year * 100) + 1;
        var s = await ArrangeAsync().ConfigureAwait(true);
        long instanceId;
        await using (var db = s.Builder.CreateContext())
        {
            var now = DateTime.UtcNow;
            var tableId = await db.TableInstances.Where(i => i.Id == s.SourceInstanceId).Select(i => i.TableDefId).SingleAsync()
                .ConfigureAwait(true);
            await s.Builder.AddPeriodAsync(s.Source, new PeriodKey(januaryKey)).ConfigureAwait(true);
            var loader = new BulkCellLoader(sql.ConnectionString, 1000);
            instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(true);
            var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(true);
            db.TableInstances.Add(new TableInstance(new PeriodKey(januaryKey), instanceId, s.Source.DocumentId, tableId, now));
            db.TableRows.Add(new TableRow(new PeriodKey(januaryKey), rowId, instanceId, RowKey.Create(s.SourceRowKey), 1, now));
            await db.SaveChangesAsync().ConfigureAwait(true);

            // The project works already: only its new month has to be opened.
            var project = await db.Projects.SingleAsync(p => p.Id == s.Source.ProjectId).ConfigureAwait(true);
            var january = await db.Periods.SingleAsync(p => p.ProjectId == project.Id && p.PeriodKeyValue == januaryKey).ConfigureAwait(true);
            january.RecomputeBoundaries(await db.PeriodPolicies.SingleAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(true), SiteZone);
            january.AdvanceTo(PeriodState.Open, now);
            await db.SaveChangesAsync().ConfigureAwait(true);
            await db.TemplateVersions.Where(v => v.Id == s.Source.TemplateVersionId)
                .ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, layout)).ConfigureAwait(true);
        }

        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

            await PatchCopyAsync(app, client, s, instanceId, januaryKey, 1m).ConfigureAwait(true);
            await using var db = s.Builder.CreateContext();
            await SettledAsync(db, s).ConfigureAwait(true);
            await CalculateByHandAsync(app, s).ConfigureAwait(true);
            await SettledAsync(db, s).ConfigureAwait(true);
            var before = await ShownInConsumerAsync(db, s).ConfigureAwait(true);
            Assert.True(before == 1m, $"The set-up is not the case: October should read 1 and shows {Text(before)}. {app.ErrorsText}");

            await PatchCopyAsync(app, client, s, instanceId, januaryKey, 2m).ConfigureAwait(true);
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

    private static async Task CalculateByHandAsync(EcrApiFactory app, Scenario s)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(
            new RecalculationRequest(s.Source.ProjectId, s.Consumer.DocumentId, PeriodKeyValue, TriggeredByUserId: null, ForceFull: true),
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
