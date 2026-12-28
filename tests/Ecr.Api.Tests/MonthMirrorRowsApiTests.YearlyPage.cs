// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearlyPage.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public abstract partial class MonthMirrorTestsBase
{
    private protected const int Jan = 202601;
}

/// <summary>
/// R4 on the page of a yearly document (template layout <c>YearWithMonthColumns</c>). The page always stands on the first month of the
/// year (<c>DocumentPage.tsx</c>), so it sends the table and the period of January whatever month is chosen in the strip.
/// </summary>
/// <remarks>
/// The requests here are built from what the page reads: the layout from the card of the document, the table from the list of tables of the
/// first month. No other month's table is named.
/// </remarks>
public sealed partial class MonthMirrorRowsApiTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData(false)]
    [InlineData(true)] // with values typed or pasted into the new row
    public Task Yearly_page_adds_a_row_while_january_is_approved(bool withValues)
        => OnYearlyPageAsync([1, 11], async (s, app, client, page) =>
        {
            await ExpectAsync(
                app, withValues ? HttpStatusCode.OK : HttpStatusCode.Created,
                withValues ? page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4"), ("M10", "5")) : page.PostRowAsync(client, "LATER"))
                .ConfigureAwait(true);

            // The first month holds the rows of the year; the other approved month does not get the row.
            Assert.Equal([Jan, Oct], (await LiveRowsAsync(s, "LATER").ConfigureAwait(true)).Select(r => r.Period));
            // What was added stays on the page.
            Assert.Contains("LATER", await page.KeysAsync(client).ConfigureAwait(true));
        });

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData(false)]
    [InlineData(true)]
    public Task Yearly_page_adds_no_row_when_every_month_is_approved(bool withValues)
        => OnYearlyPageAsync([.. Enumerable.Range(1, 12)], async (s, app, client, page) =>
        {
            var body = await ExpectAsync(
                app, HttpStatusCode.Forbidden,
                withValues ? page.PatchNewRowAsync(client, "NOPE", ("PLAIN", "4")) : page.PostRowAsync(client, "NOPE")).ConfigureAwait(true);

            Assert.Equal("DocumentApproved", ReasonOf(body));
            Assert.Empty(await LiveRowsAsync(s, "NOPE").ConfigureAwait(true));
        });

    /// <summary>A value of an approved month in a new row: refused, and the way out named is one that exists on this page.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData("M1", "January 2026")]
    [InlineData("M11", "November 2026")]
    public Task Yearly_page_names_the_approved_month_whose_value_a_new_row_has(string column, string month)
        => OnYearlyPageAsync([1, 11], async (s, app, client, page) =>
        {
            var body = await ExpectAsync(
                app, HttpStatusCode.Forbidden, page.PatchNewRowAsync(client, "TYPED", ("PLAIN", "4"), (column, "5"))).ConfigureAwait(true);

            Assert.Contains("err.ECR-ACCS-0403.newRowApprovedMonthValues", body, StringComparison.Ordinal);
            var detail = JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString();
            Assert.Contains(month, detail, StringComparison.Ordinal);
            Assert.Contains("TYPED", detail, StringComparison.Ordinal);
            Assert.False(JsonDocument.Parse(body).RootElement.TryGetProperty("reason", out var reason), reason.ToString());
            Assert.Empty(await LiveRowsAsync(s, "TYPED").ConfigureAwait(true));

            // The way out the text names.
            await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "TYPED", ("PLAIN", "4"))).ConfigureAwait(true);
        });

    /// <summary>
    /// The page never opens the table of November, so the return itself has to bring the rows of the year; otherwise the totals and the
    /// reports of November miss them, also after the next approval.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public Task Month_returned_to_work_gets_the_rows_added_after_its_approval()
        => OnYearlyPageAsync([11], async (s, app, client, page) =>
        {
            await ExpectAsync(app, HttpStatusCode.Created, page.PostRowAsync(client, "LATER")).ConfigureAwait(true);
            await ExpectAsync(app, HttpStatusCode.Created, page.PostRowAsync(client, "REMOVED")).ConfigureAwait(true);
            await using (var db = s.Builder.CreateContext())
            {
                await db.TableRows.Where(r => r.RowKeyValue == "REMOVED" && db.TableInstances.Any(
                        i => i.Id == r.TableInstanceId && i.PeriodKeyValue == r.PeriodKeyValue && i.DocumentId == s.Doc.DocumentId))
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.IsDeleted, true)).ConfigureAwait(true);
            }

            Assert.Equal([Jan, Oct], (await LiveRowsAsync(s, "LATER").ConfigureAwait(true)).Select(r => r.Period));

            await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11)).ConfigureAwait(true);

            var rows = await LiveRowsAsync(s, "LATER").ConfigureAwait(true);
            Assert.Equal([Jan, Oct, 202611], rows.Select(r => r.Period));
            Assert.Single(rows.Select(r => r.Ordinal).Distinct());
            Assert.Empty(await LiveRowsAsync(s, "REMOVED").ConfigureAwait(true));
            // The journal of November tells of the new row, so the results of November count as out of date.
            Assert.Equal(1, await JournalAsync(s, 202611, "LATER").ConfigureAwait(true));

            await ApproveAgainAsync(s, 11).ConfigureAwait(true);
            Assert.Equal([Jan, Oct, 202611], (await LiveRowsAsync(s, "LATER").ConfigureAwait(true)).Select(r => r.Period));
        });

    /// <summary>
    /// The return asks for the recalculation of its month, also when an earlier job of the month still waits: then the two become one.
    /// </summary>
    /// <remarks>
    /// The request itself is looked for, not the number of jobs: a waiting job takes it in, and the count stays.
    /// Mutation: no <c>MarkAsync</c> in <c>ReopenDocumentHandler</c> - both cases are red.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData(false)]
    [InlineData(true)]
    public Task Month_returned_to_work_with_an_added_row_queues_its_recalculation(bool earlierJobWaits)
        => OnYearlyPageAsync(earlierJobWaits ? [] : [11], async (s, app, client, page) =>
        {
            var target = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(
                CalculationTrigger.AutoTargetOf(s.Doc.DocumentId, new PeriodKey(202611)));
            await using var db = s.Builder.CreateContext();
            if (earlierJobWaits)
            {
                // An edit and at once the approval: the job was asked for while the month was open, an approved one gets none.
                using (var scope = app.Services.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<ICalculationTrigger>()
                        .RequestAfterEditAsync(s.Doc.DocumentId, new PeriodKey(202611), CancellationToken.None).ConfigureAwait(true);
                }

                await ApproveAsync(s, 11, markIsKnown: true).ConfigureAwait(true);
                Assert.Equal(1, await WaitingAsync(db).ConfigureAwait(true));
            }

            await ExpectAsync(app, HttpStatusCode.Created, page.PostRowAsync(client, "LATER")).ConfigureAwait(true);
            Assert.Equal([Jan, Oct], (await LiveRowsAsync(s, "LATER").ConfigureAwait(true)).Select(r => r.Period));

            var asked = new List<string>();
            using (new SqlClientCommandCounter(new CommandTally(), c =>
            {
                if (Measuring.Value is { Value: true } && c.CommandText.Contains("ecr:jobqueue-enqueue", StringComparison.Ordinal))
                {
                    asked.AddRange(c.Parameters.Cast<System.Data.Common.DbParameter>().Select(p => p.Value).OfType<string>());
                }

                return true;
            }))
            {
                Measuring.Value = new StrongBox<bool>(true);
                try
                {
                    await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11)).ConfigureAwait(true);
                }
                finally
                {
                    Measuring.Value = null;
                }
            }

            Assert.Equal([Jan, Oct, 202611], (await LiveRowsAsync(s, "LATER").ConfigureAwait(true)).Select(r => r.Period));
            Assert.Contains(asked, a => a.Contains(target, StringComparison.Ordinal));
            Assert.Equal(1, await WaitingAsync(db).ConfigureAwait(true));

            async Task<int> WaitingAsync(EcrDbContext context) => (await context.Database.SqlQuery<int>(
                $"SELECT COUNT(*) AS Value FROM itg.JobProgress WHERE TargetKey = {target} AND State = 'Queued'").ToListAsync().ConfigureAwait(false)).Single();
        }, databaseQueue: true);

    /// <summary>
    /// The whole way of a returned month: a row is added while November is approved, November comes back to work, the queue calculates it, and the
    /// page shows the number of November in that row. The tests beside this one end at the request to the queue, or start with a calculation.
    /// </summary>
    /// <remarks>
    /// Mutations, each red here: no <c>MarkAsync</c> in <c>ReopenDocumentHandler</c> (nobody calculates), no <c>AddMissingRowsOfYearAsync</c> there
    /// (November has no row to calculate).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [Trait("Finding", "D46")]
    public Task Month_returned_to_work_shows_its_number_in_the_row_added_meanwhile()
        => OnYearlyPageAsync(
            [11],
            async (s, app, client, page) =>
            {
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("M10", "5"))).ConfigureAwait(true);

                // The calculation of the edit is over: what comes later is brought by the return alone.
                await UntilAsync(() => NothingRunsAsync(s), tries: 300).ConfigureAwait(true);
                Assert.True(await NothingRunsAsync(s).ConfigureAwait(true), await StateAsync(s).ConfigureAwait(true));
                Assert.DoesNotContain(
                    await CalculatedAsync(s, s.ColumnCodes["M11"]).ConfigureAwait(true), c => c.Row == "LATER" && c.Period == 202611);

                var answer = await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11)).ConfigureAwait(true);

                await UntilAsync(async () => await OfNovemberOnPageAsync().ConfigureAwait(false) == 15m, tries: 300).ConfigureAwait(true);
                var shown = await OfNovemberOnPageAsync().ConfigureAwait(true);
                Assert.True(
                    shown == 15m,
                    $"the page shows '{shown}'\nanswer: {answer}\n{await StateAsync(s).ConfigureAwait(true)}\nserver: {app.ErrorsText}");
                Assert.Contains((202611, "LATER", (decimal?)15m), await CalculatedAsync(s, s.ColumnCodes["M11"]).ConfigureAwait(true));

                async Task<decimal?> OfNovemberOnPageAsync()
                    => (await RowOnPageAsync(client, page, "LATER").ConfigureAwait(false)).GetProperty("cells")
                        .TryGetProperty(s.ColumnCodes["M11"], out var cell)
                       && decimal.TryParse(cell.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                        ? number
                        : null;
            },
            databaseQueue: true,
            beforeStart: s => AddFormulaOfMonthAsync(s, "M11", "M10"),
            services: _ => services => services.AddHostedService<JobWorker>());

    /// <summary>In documents with a table per month (no routing) the rows of January are January's own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Month_returned_to_work_gets_no_rows_of_another_month_when_every_month_has_its_own()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await MayReopenAsync(s).ConfigureAwait(true);
        await ApproveAsync(s, 11, markIsKnown: true).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: false).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Jan, "JANUARY")).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11)).ConfigureAwait(true);

        Assert.Equal([Jan], (await LiveRowsAsync(s, "JANUARY").ConfigureAwait(true)).Select(r => r.Period));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Returning_a_month_takes_the_same_number_of_commands_for_more_missing_rows()
    {
        var one = await MeasureReturnAsync(1).ConfigureAwait(true);
        var many = await MeasureReturnAsync(9).ConfigureAwait(true);

        output.WriteLine($"1 missing row = {one.Total}, 9 = {many.Total}\n{one.Format()}");
        Assert.True(one.Total == many.Total, $"{one.Total} and {many.Total}\n--- one:\n{one.Format()}\n--- many:\n{many.Format()}");
    }

    private async Task<CommandTallySnapshot> MeasureReturnAsync(int rows)
    {
        CommandTallySnapshot? seen = null;
        await OnYearlyPageAsync([11], async (s, app, client, page) =>
        {
            for (var i = 0; i < rows; i++)
            {
                await ExpectAsync(app, HttpStatusCode.Created, page.PostRowAsync(client, $"LATER{i}")).ConfigureAwait(false);
            }

            seen = await MeasureAsync(() => ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11))).ConfigureAwait(false);
            for (var i = 0; i < rows; i++)
            {
                Assert.Contains(202611, (await LiveRowsAsync(s, $"LATER{i}").ConfigureAwait(false)).Select(r => r.Period));
            }
        }, cachesStay: true).ConfigureAwait(false);
        return seen!;
    }
}

public abstract partial class MonthMirrorTestsBase
{
    /// <summary>What the page of a yearly document knows after it was opened.</summary>
    private protected sealed record YearlyPage(Scenario S, long TableInstanceId)
    {
        public Task<HttpResponseMessage> PostRowAsync(HttpClient client, string rowKey)
            => client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{S.Doc.DocumentId}/rows", UriKind.Relative), new { tableInstanceId = TableInstanceId, rowKey });

        public Task<HttpResponseMessage> PatchNewRowAsync(HttpClient client, string rowKey, params (string Alias, string Value)[] cells)
            => PatchRowAsync(client, rowKey, baseVersion: null, cells);

        /// <summary>An edit with the version of the row the page has read; <c>null</c> - the row is not there yet.</summary>
        public Task<HttpResponseMessage> PatchRowAsync(
            HttpClient client, string rowKey, string? baseVersion, params (string Alias, string Value)[] cells)
            => client.PatchAsJsonAsync(
                new Uri($"/api/v1/documents/{S.Doc.DocumentId}/cells", UriKind.Relative),
                new
                {
                    tableInstanceId = TableInstanceId,
                    periodKey = Jan,
                    origin = "UserEdit",
                    rows = new[]
                    {
                        new
                        {
                            rowKey,
                            baseVersion,
                            cells = cells.Select(c => new { columnCode = S.ColumnCodes[c.Alias], value = c.Value }).ToArray(),
                        },
                    },
                });

        /// <summary>An edit of a row that is on the page, with the values the person sees: a cell of another month is saved only with them.</summary>
        public Task<HttpResponseMessage> PatchSeenRowAsync(
            HttpClient client, JsonElement row, params (string Alias, string Value)[] cells)
            => client.PatchAsJsonAsync(
                new Uri($"/api/v1/documents/{S.Doc.DocumentId}/cells", UriKind.Relative),
                new
                {
                    tableInstanceId = TableInstanceId,
                    periodKey = Jan,
                    origin = "UserEdit",
                    rows = new[]
                    {
                        new
                        {
                            rowKey = row.GetProperty("rowKey").GetString(),
                            baseVersion = row.GetProperty("rowVersion").GetString(),
                            cells = cells.Select(c => new
                            {
                                columnCode = S.ColumnCodes[c.Alias],
                                value = c.Value,
                                expected = SeenCell.Of(row, S.ColumnCodes[c.Alias]),
                            }).ToArray(),
                        },
                    },
                });

        public async Task<List<string>> KeysAsync(HttpClient client)
        {
            using var response = await client.GetAsync(new Uri(
                $"/api/v1/documents/{S.Doc.DocumentId}/tables/{TableInstanceId}?periodKey={Jan}", UriKind.Relative)).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}");
            return [.. JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("rowKey").GetString()!)];
        }
    }

    /// <summary>A yearly document with tables of January, October and November, opened as its page opens it.</summary>
    private protected async Task OnYearlyPageAsync(
        int[] approved, Func<Scenario, EcrApiFactory, HttpClient, YearlyPage, Task> act, string? requiredColumn = null, bool databaseQueue = false,
        Func<Scenario, Task>? beforeStart = null, Func<Scenario, Action<IServiceCollection>>? services = null, bool cachesStay = false)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(false);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                await db.TemplateVersions.Where(v => v.Id == s.Doc.TemplateVersionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns)).ConfigureAwait(false);
                if (requiredColumn is not null)
                {
                    var column = s.ColumnIds[requiredColumn];
                    await db.ColumnDefs.Where(c => c.Id == column)
                        .ExecuteUpdateAsync(u => u.SetProperty(c => c.IsRequired, true)).ConfigureAwait(false);
                }
            }

            if (beforeStart is not null)
            {
                await beforeStart(s).ConfigureAwait(false);
            }

            await MayReopenAsync(s).ConfigureAwait(false);
            foreach (var month in approved)
            {
                await ApproveAsync(s, month, markIsKnown: true).ConfigureAwait(false);
            }

            var (app, client) = await BootAsync(s, flag: false, measured: true, databaseQueue, services?.Invoke(s), cachesStay).ConfigureAwait(false);
            using var _ = app;
            using var __ = client;

            var card = JsonDocument.Parse(await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}?periodKey={Oct}").ConfigureAwait(false));
            Assert.Equal(nameof(TemplateLayout.YearWithMonthColumns), card.RootElement.GetProperty("templateLayout").GetString());
            var tables = JsonDocument.Parse(
                await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}/tables?periodKey={Jan}").ConfigureAwait(false));
            var table = tables.RootElement.EnumerateArray().Single(t => t.GetProperty("tableDefId").GetInt32() == s.Doc.TableDefId);

            await act(s, app, client, new YearlyPage(s, table.GetProperty("tableInstanceId").GetInt64())).ConfigureAwait(false);
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]).ConfigureAwait(false);
        }
    }

    private protected static async Task<string> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode}\n{text}");
        return text;
    }

    private protected static async Task<int> JournalAsync(Scenario s, int period, string rowKey)
    {
        await using var db = s.Builder.CreateContext();
        return (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM aud.RowChange
            WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {period} AND RowKey = {rowKey} AND Action = 1
            """).ToListAsync().ConfigureAwait(false)).Single();
    }
}
