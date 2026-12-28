// tests/Ecr.Api.Tests/WaitingValuesDecisionApiTests.Left.cs
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>fx-waiting-values-which-left: which values were left as approved, by whom and when.</summary>
public sealed partial class WaitingValuesDecisionApiTests
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>
    /// Every value left is found with its cell, the approved value, the one of the source, and who left it and when: also when two people decided
    /// at different times and when there are more than one answer holds. The number of commands of a page is the same for 1 and for 1,000 values.
    /// </summary>
    [Theory]
    [InlineData(Months.Year)]
    [InlineData(Months.Copies)]
    public async Task Each_value_left_as_approved_is_listed_with_who_left_it_and_when(Months months)
    {
        const int values = 1000;
        var shared = months != Months.Copies;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            First, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed,
            layoutKind: shared ? TableLayoutKind.MonthsInColumns : TableLayoutKind.PerPeriodInstance, monthColumns: shared ? 12 : 0);
        try
        {
            var month = shared ? Later : First;
            var rowKey = await PrepareAsync(builder, doc, months == Months.Year, shared, month);
            var one = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true);
            var other = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true);
            var blocker = new WaitingBlocker(doc.SheetDefId, null, [month], shared);
            // One value has a row in the table; the source brings rows for the rest.
            var brought = Enumerable.Range(1, values - 1).Select(n => (Row: $"NEW-{n:D4}", Number: n.ToString(CultureInfo.InvariantCulture))).ToList();
            await ObserveRowsAsync(builder, doc, [(rowKey, "7.5")], doc.ColumnDefIds[0], blocker);

            using var app = CreateApp(routing: false, RequestCommands.TemplateWindow);
            // Else the commands run outside the flow that says whose they are.
            app.Server.PreserveExecutionContext = true;
            using var ofOne = await SignInAsync(app, one);
            using var ofOther = await SignInAsync(app, other);

            async Task<JsonElement> IssueAsync(bool left)
                => Assert.Single(
                    (await GetJsonAsync(app, ofOne, $"/api/v1/documents/{doc.DocumentId}/calculation-issues?periodKey={month}"))
                    .GetProperty("waitingValues").EnumerateArray(), i => i.GetProperty("left").GetBoolean() == left);
            async Task LeaveAsync(HttpClient client)
            {
                var stamp = (await IssueAsync(left: false)).GetProperty("stamp").GetString();
                var done = await client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{doc.DocumentId}/waiting-values/decision", UriKind.Relative),
                    new { sheetDefId = doc.SheetDefId, periodKey = month, stamp, left = true });
                Assert.True(done.StatusCode == HttpStatusCode.NoContent, $"{done.StatusCode}: {app.ErrorsText}");
            }

            var sent = new ConcurrentQueue<string>();
            using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
            {
                // The settings of the application (a maintenance window and the like) are kept for seconds and read again by whatever request
                // comes next: a page of values does not ask for them.
                if (Measuring.Value is not { Value: true } || command.CommandText.Contains("SystemSetting", StringComparison.Ordinal))
                {
                    return false;
                }

                sent.Enqueue(command.CommandText);
                return true;
            });
            async Task<(JsonElement Page, string[] Commands)> PageAsync(JsonElement of, int skip)
            {
                sent.Clear();
                var flag = new StrongBox<bool>(true);
                Measuring.Value = flag;
                try
                {
                    var page = await GetJsonAsync(
                        app, ofOne,
                        $"/api/v1/documents/{doc.DocumentId}/waiting-values?periodKey={month}&stamp={of.GetProperty("stamp").GetString()}"
                        + $"&left={(of.GetProperty("left").GetBoolean() ? "true" : "false")}&skip={skip}");
                    return (page, [.. sent]);
                }
                finally
                {
                    flag.Value = false;
                    Measuring.Value = null;
                }
            }

            var alone = await IssueAsync(left: false);
            await PageAsync(alone, 0);
            var ofOneValue = (await PageAsync(alone, 0)).Commands;
            Assert.True(ofOneValue.Length > 0, "The commands of the page are not counted.");
            await ObserveRowsAsync(builder, doc, [(rowKey, "7.5"), .. brought], doc.ColumnDefIds[0], blocker);

            // The first leaves all of them; the source has another number for one cell, and the second leaves that one.
            await LeaveAsync(ofOne);
            await ObserveRowsAsync(builder, doc, [(rowKey, "9")], doc.ColumnDefIds[0], blocker);
            await LeaveAsync(ofOther);

            var issue = await IssueAsync(left: true);
            Assert.Equal(values, issue.GetProperty("count").GetInt32());
            var found = new List<JsonElement>();
            var commands = new List<string[]>();
            while (found.Count < values)
            {
                var (page, used) = await PageAsync(issue, found.Count);
                commands.Add(used);
                Assert.Equal(values, page.GetProperty("total").GetInt32());
                var items = page.GetProperty("items").EnumerateArray().ToList();
                Assert.InRange(items.Count, 1, 100);
                found.AddRange(items);
            }

            // The message names what one page asked and the page of one value did not.
            Assert.All(commands, used => Assert.True(
                ofOneValue.Length == used.Length,
                $"{used.Length} commands, {ofOneValue.Length} for one value; more: {string.Join("\n", used.Except(ofOneValue))}"));
            Assert.Equal(values, found.Select(v => v.GetProperty("rowKey").GetString()).Distinct().Count());
            // The issue itself carries the first page, value for value.
            Assert.Equal(
                issue.GetProperty("values").EnumerateArray().Select(v => v.GetRawText()),
                found.Take(100).Select(v => v.GetRawText()));

            var mine = Assert.Single(found, v => v.GetProperty("rowKey").GetString() == rowKey);
            Assert.Equal(
                ("3", "9", other.Name),
                (mine.GetProperty("approved").GetString(), mine.GetProperty("source").GetString(), mine.GetProperty("leftBy").GetString()));
            var rest = found.Where(v => v.GetProperty("rowKey").GetString() != rowKey).ToList();
            Assert.All(rest, v => Assert.Equal(one.Name, v.GetProperty("leftBy").GetString()));
            Assert.All(rest, v => Assert.True(v.GetProperty("leftAt").GetDateTime() < mine.GetProperty("leftAt").GetDateTime()));
            Assert.Equal(
                brought.Select(b => (b.Row, b.Number)),
                rest.Select(v => (v.GetProperty("rowKey").GetString()!, v.GetProperty("source").GetString()!)).Order());

            // The list has changed since: said, not answered with another list.
            await ObserveRowsAsync(builder, doc, [(rowKey, "11")], doc.ColumnDefIds[0], blocker);
            using var stale = await ofOne.GetAsync(new Uri(
                $"/api/v1/documents/{doc.DocumentId}/waiting-values?periodKey={month}&stamp={issue.GetProperty("stamp").GetString()}&left=true&skip=0",
                UriKind.Relative));
            await RefusedAsync(stale, "waitingListChanged");
        }
        finally
        {
            await using var db = builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// Whoever may not see a column gets no value of it, only how many of them were left; whoever may not see the document gets nothing.
    /// </summary>
    [Fact]
    public async Task Values_left_in_a_column_the_reader_may_not_see_are_only_counted()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            First, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        try
        {
            var rowKey = await PrepareAsync(builder, doc, yearLayout: true, shared: true, Later);
            var decider = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true);
            var reader = await AddUserAsync(builder, doc, GrantLevel.Read, mayReopen: false);
            await using (var db = builder.CreateContext())
            {
                var role = await db.RoleAssignments.Where(a => a.UserId == db.Users.Single(u => u.UserName == reader.Name).Id).Select(a => a.RoleId).SingleAsync();
                db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Column, doc.ColumnDefIds[1], GrantLevel.Read, isDeny: true));
                await db.SaveChangesAsync();
            }

            var blocker = new WaitingBlocker(doc.SheetDefId, null, [Later], true);
            await ObserveRowsAsync(builder, doc, [(rowKey, "7.5")], doc.ColumnDefIds[0], blocker);
            await ObserveRowsAsync(builder, doc, [(rowKey, "7318884021"), ("NEW-1", "7318884022")], doc.ColumnDefIds[1], blocker);
            using var app = CreateApp(routing: false);
            using var deciding = await SignInAsync(app, decider);
            using var reading = await SignInAsync(app, reader);

            async Task<JsonElement> IssueAsync(HttpClient client)
                => Assert.Single(
                    (await GetJsonAsync(app, client, $"/api/v1/documents/{doc.DocumentId}/calculation-issues?periodKey={First}&year=true"))
                    .GetProperty("waitingValues").EnumerateArray());

            var issue = await IssueAsync(deciding);
            Assert.Equal((3, 0), (issue.GetProperty("count").GetInt32(), issue.GetProperty("hiddenCount").GetInt32()));
            var done = await deciding.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{doc.DocumentId}/waiting-values/decision", UriKind.Relative),
                new { sheetDefId = doc.SheetDefId, periodKey = Later, stamp = issue.GetProperty("stamp").GetString(), left = true });
            Assert.True(done.StatusCode == HttpStatusCode.NoContent, $"{done.StatusCode}: {app.ErrorsText}");

            issue = await IssueAsync(reading);
            Assert.Equal(
                (true, 1, 2),
                (issue.GetProperty("left").GetBoolean(), issue.GetProperty("count").GetInt32(), issue.GetProperty("hiddenCount").GetInt32()));
            var url = $"/api/v1/documents/{doc.DocumentId}/waiting-values?periodKey={First}&stamp={issue.GetProperty("stamp").GetString()}&left=true&skip=0";
            var page = await GetJsonAsync(app, reading, url);
            Assert.Equal(rowKey, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("rowKey").GetString());
            // Ten digits: a shorter number turns up in the stamp and in ids too.
            Assert.DoesNotContain("731888402", page.GetRawText() + issue.GetRawText(), StringComparison.Ordinal);

            // The document of another project.
            var elsewhere = await builder.BuildAsync(First, columnCount: 1, rowCount: 1);
            var stranger = await AddUserAsync(builder, elsewhere, GrantLevel.Read, mayReopen: false);
            using var ofStranger = await SignInAsync(app, stranger);
            using var refused = await ofStranger.GetAsync(new Uri(url, UriKind.Relative));
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }
        finally
        {
            await using var db = builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>What a run records for several rows of one column.</summary>
    private static async Task ObserveRowsAsync(
        TestDocumentBuilder builder, TestDocument doc, IReadOnlyList<(string Row, string Number)> cells, int column, WaitingBlocker blocker)
    {
        await using var db = builder.CreateContext();
        var stored = await db.WaitingCellValues.AsNoTracking().Where(w => w.DocumentId == doc.DocumentId).ToListAsync();
        var plan = WaitingValuePlan.Of(
            stored,
            new WaitingValueWrite(
                doc.DocumentId, doc.TableDefId, doc.TableInstanceId, First, WaitingValueOrigin.Collection,
                [
                    .. cells.Select(c => new WaitingCellOutcome(
                        new WaitingCellAddress(c.Row, column), WaitingCellResult.Held, WaitingValueReason.ApprovedMonth, c.Number, [blocker], 7001, 7002)),
                ]),
            DateTime.UtcNow);
        await new WaitingValueStore(db).SaveAsync(plan, CancellationToken.None);
    }
}
