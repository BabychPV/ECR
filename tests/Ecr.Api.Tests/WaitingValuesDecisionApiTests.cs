// tests/Ecr.Api.Tests/WaitingValuesDecisionApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-held-back-values: a value of a source that waits for an approved month is an issue of the document; whoever may reopen the month may
/// also leave the approved value, which hides the issue and changes nothing else.
/// </summary>
/// <remarks>Every document has a template, sheet, table and columns with names of its own.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-held-back-values")]
public sealed partial class WaitingValuesDecisionApiTests(SqlServerFixture sql)
{
    private const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private const int First = 209901;
    private const int Later = 209911;
    private static readonly DateTime Approved = new(2026, 11, 14, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>How the document keeps its months.</summary>
    public enum Months
    {
        /// <summary>The yearly layout.</summary>
        Year,

        /// <summary>Months in columns of a version that is not yearly: with the routing of all versions a value without a month is shared.</summary>
        Columns,

        /// <summary>A copy per month.</summary>
        Copies,
    }

    [Theory]
    [InlineData(Months.Year, false)]
    [InlineData(Months.Year, true)]
    [InlineData(Months.Columns, true)]
    [InlineData(Months.Copies, false)]
    [InlineData(Months.Copies, true)]
    public async Task Approved_values_are_left_by_whoever_may_reopen_until_one_of_the_two_values_is_another(Months months, bool routing)
    {
        var shared = months != Months.Copies;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            First, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed,
            layoutKind: shared ? TableLayoutKind.MonthsInColumns : TableLayoutKind.PerPeriodInstance, monthColumns: shared ? 12 : 0);
        try
        {
            // The value of the year stands in the first month of it and is held back by a later one; a value of a month by that month.
            var month = shared ? Later : First;
            var rowKey = await PrepareAsync(builder, doc, months == Months.Year, shared, month);
            var decider = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true);
            var reader = await AddUserAsync(builder, doc, GrantLevel.Read, mayReopen: false);
            var blocker = new WaitingBlocker(doc.SheetDefId, null, [month], shared);
            await ObserveAsync(builder, doc, rowKey, "7.5", blocker);

            using var app = CreateApp(routing);
            using var deciding = await SignInAsync(app, decider);
            using var reading = await SignInAsync(app, reader);
            var issuesUrl = $"/api/v1/documents/{doc.DocumentId}/calculation-issues?periodKey={month}";

            async Task<JsonElement> OnlyAsync(HttpClient client, string url)
                => Assert.Single((await GetJsonAsync(app, client, url)).GetProperty("waitingValues").EnumerateArray());
            async Task<int?> CountInListAsync()
                => (await GetJsonAsync(app, deciding, $"/api/v1/documents?limit=200&periodKey={month}"))
                    .GetProperty("items").EnumerateArray().Single(d => d.GetProperty("id").GetInt64() == doc.DocumentId)
                    .GetProperty("warningCount") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : null;
            Task<HttpResponseMessage> DecideAsync(HttpClient client, string stamp, bool left)
                => client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{doc.DocumentId}/waiting-values/decision", UriKind.Relative),
                    new { sheetDefId = doc.SheetDefId, periodKey = month, stamp, left });

            // The month and the year say the same.
            var issue = await OnlyAsync(deciding, issuesUrl);
            Assert.Equal(issue.GetRawText(), (await OnlyAsync(deciding, issuesUrl + "&year=true")).GetRawText());
            var held = Assert.Single(issue.GetProperty("blocking").EnumerateArray());
            Assert.Equal(
                ("Waiting", doc.SheetCode, month, 1, false, true),
                (issue.GetProperty("state").GetString(), held.GetProperty("sheetCode").GetString(), held.GetProperty("periodKey").GetInt32(),
                    issue.GetProperty("count").GetInt32(), issue.GetProperty("left").GetBoolean(), held.GetProperty("canDecide").GetBoolean()));
            var value = Assert.Single(issue.GetProperty("values").EnumerateArray());
            Assert.Equal(
                (rowKey, "3", "7.5", true, shared),
                (value.GetProperty("rowKey").GetString(), value.GetProperty("approved").GetString(), value.GetProperty("source").GetString(),
                    value.GetProperty("rowExists").GetBoolean(), value.GetProperty("shared").GetBoolean()));
            Assert.Equal(1, await CountInListAsync());

            // Whoever may not reopen the month sees it and cannot decide, not even past the screen.
            var stamp = issue.GetProperty("stamp").GetString()!;
            Assert.False(Assert.Single((await OnlyAsync(reading, issuesUrl)).GetProperty("blocking").EnumerateArray()).GetProperty("canDecide").GetBoolean());
            Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(reading, stamp, left: true)).StatusCode);

            // Another number than the person has seen is not hidden.
            await ObserveAsync(builder, doc, rowKey, "8", blocker);
            await RefusedAsync(await DecideAsync(deciding, stamp, left: true), "waitingSourceChanged");
            issue = await OnlyAsync(deciding, issuesUrl);
            Assert.False(issue.GetProperty("left").GetBoolean());

            // Nor another approval than the one she looked at: the approved number may be another now.
            stamp = issue.GetProperty("stamp").GetString()!;
            await ApprovedAgainAsync(builder, doc, 3m, Approved.AddMinutes(1));
            await RefusedAsync(await DecideAsync(deciding, stamp, left: true), "waitingApprovalChanged");
            issue = await OnlyAsync(deciding, issuesUrl);

            stamp = issue.GetProperty("stamp").GetString()!;
            var done = await DecideAsync(deciding, stamp, left: true);
            Assert.True(done.StatusCode == HttpStatusCode.NoContent, $"{done.StatusCode}: {app.ErrorsText}");
            issue = await OnlyAsync(deciding, issuesUrl);
            Assert.True(issue.GetProperty("left").GetBoolean());
            await RefusedAsync(await DecideAsync(deciding, stamp, left: true), "waitingAlreadyDecided");
            Assert.Equal(decider.Name, issue.GetProperty("leftBy").GetString());
            Assert.InRange(issue.GetProperty("leftAt").GetDateTime().ToUniversalTime(), DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
            Assert.Contains(await CountInListAsync(), new int?[] { null, 0 });
            Assert.Equal((DocumentStatus.Approved, 3m), await StateAndNumberAsync(builder, doc, month));

            // The same number with other blockers keeps the decision; another number does not.
            await ObserveAsync(builder, doc, rowKey, "8", blocker with { Periods = [month, month + 1] });
            Assert.True((await OnlyAsync(deciding, issuesUrl)).GetProperty("left").GetBoolean());
            await ObserveAsync(builder, doc, rowKey, "9", blocker);
            issue = await OnlyAsync(deciding, issuesUrl);
            Assert.False(issue.GetProperty("left").GetBoolean());
            Assert.Equal(1, await CountInListAsync());

            // Taken back by the same person.
            stamp = issue.GetProperty("stamp").GetString()!;
            Assert.Equal(HttpStatusCode.NoContent, (await DecideAsync(deciding, stamp, left: true)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await DecideAsync(deciding, stamp, left: false)).StatusCode);
            Assert.False((await OnlyAsync(deciding, issuesUrl)).GetProperty("left").GetBoolean());
            Assert.Equal(HttpStatusCode.NoContent, (await DecideAsync(deciding, stamp, left: true)).StatusCode);
            await using (var db = builder.CreateContext())
            {
                Assert.Equal(
                    ["leftAsApproved=1", "leftAsApproved=1", "leftTakenBack=1", "leftAsApproved=1"],
                    await db.ApprovalEvents.AsNoTracking()
                        .Where(e => e.DocumentId == doc.DocumentId && e.Action == ApprovalAction.WaitingValuesDecided)
                        .OrderBy(e => e.Id).Select(e => e.Reason).ToListAsync());
            }

            // A later approval of the same number asks nothing again; another approved number does.
            await ApprovedAgainAsync(builder, doc, 3m, Approved.AddDays(400));
            Assert.True((await OnlyAsync(deciding, issuesUrl)).GetProperty("left").GetBoolean());
            Assert.Contains(await CountInListAsync(), new int?[] { null, 0 });
            await ApprovedAgainAsync(builder, doc, 5m, Approved.AddDays(400));
            Assert.False((await OnlyAsync(deciding, issuesUrl)).GetProperty("left").GetBoolean());
            Assert.Equal(1, await CountInListAsync());
        }
        finally
        {
            await using var db = builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// A number of the year held back by three approved months is one line and one number in the list; a month reopened leaves the other two, and
    /// after the last one the number is being written: no issue until two days have passed, then one in the list and in the document.
    /// </summary>
    [Fact]
    public async Task Several_approved_months_are_one_issue_and_the_list_counts_what_the_document_shows()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            First, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        try
        {
            var rowKey = await PrepareAsync(builder, doc, yearLayout: true, shared: true, Later);
            int[] months = [Later - 2, Later - 1, Later];
            await using (var db = builder.CreateContext())
            {
                foreach (var month in months[..2])
                {
                    var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, month);
                    state.Submit(userId: 1, Approved.AddHours(-1));
                    state.Approve(userId: 1, Approved);
                    db.ApprovalStates.Add(state);
                }

                await db.SaveChangesAsync();
            }

            await ObserveAsync(builder, doc, rowKey, "7.5", new WaitingBlocker(doc.SheetDefId, null, months, true));
            // The list gives the number of a year only to a reader without limits by month (HidesInSomeMonth).
            var decider = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true, wholeProject: true);
            using var app = CreateApp(routing: false);
            using var client = await SignInAsync(app, decider);

            async Task<(string? State, int[] Blocking, string InList)> ReadAsync()
            {
                var issue = Assert.Single(
                    (await GetJsonAsync(app, client, $"/api/v1/documents/{doc.DocumentId}/calculation-issues?periodKey={First}&year=true"))
                    .GetProperty("waitingValues").EnumerateArray());
                var row = (await GetJsonAsync(app, client, $"/api/v1/documents?limit=200&year={First / 100}"))
                    .GetProperty("items").EnumerateArray().Single(d => d.GetProperty("id").GetInt64() == doc.DocumentId);
                return (
                    issue.GetProperty("state").GetString(),
                    [.. issue.GetProperty("blocking").EnumerateArray().Select(b => b.GetProperty("periodKey").GetInt32())],
                    // The raw text: "null" (the reader gets no number) is not "0".
                    row.GetProperty("warningCount").GetRawText());
            }

            async Task ReopenedAsync(int[] which, DateTime at)
            {
                await using var db = builder.CreateContext();
                await db.ApprovalStates.Where(a => a.DocumentId == doc.DocumentId && which.Contains(a.PeriodKey))
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, DocumentStatus.Draft).SetProperty(a => a.ReopenedAt, at)
                        .SetProperty(a => a.ReopenedByUserId, 1).SetProperty(a => a.ReopenReason, "test"));
            }

            var seen = await ReadAsync();
            Assert.Equal(("Waiting", "1"), (seen.State, seen.InList));
            Assert.Equal(months, seen.Blocking);
            var summary = await GetJsonAsync(app, client, $"/api/v1/documents/summary?year={First / 100}");
            Assert.Equal(1, summary.GetProperty("withIssues").GetInt32());

            await ReopenedAsync([Later], DateTime.UtcNow);
            seen = await ReadAsync();
            Assert.Equal(("Waiting", "1"), (seen.State, seen.InList));
            Assert.Equal(months[..2], seen.Blocking);

            await ReopenedAsync(months, DateTime.UtcNow);
            seen = await ReadAsync();
            Assert.Equal(("BeingWritten", "0"), (seen.State, seen.InList));
            await ReopenedAsync(months, DateTime.UtcNow.AddDays(-3));
            seen = await ReadAsync();
            Assert.Equal(("Stuck", "1"), (seen.State, seen.InList));

            // Approved once more: the stored months of the set are the same, the state decides.
            await using (var db = builder.CreateContext())
            {
                await db.ApprovalStates.Where(a => a.DocumentId == doc.DocumentId && a.PeriodKey == Later)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, DocumentStatus.Approved));
            }

            seen = await ReadAsync();
            Assert.Equal(("Waiting", "1"), (seen.State, seen.InList));
            Assert.Equal([Later], seen.Blocking);

            // The next run of the source names other months: they count from then on, and the former ones do not.
            await ObserveAsync(builder, doc, rowKey, "7.5", new WaitingBlocker(doc.SheetDefId, null, months[..2], true));
            await ReopenedAsync(months[..2], DateTime.UtcNow);
            seen = await ReadAsync();
            Assert.Equal(("BeingWritten", "0"), (seen.State, seen.InList));
        }
        finally
        {
            await using var db = builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// A sheet excluded from the document asks nobody anything: the list, the summary and the issues of the document say so together, and
    /// say it again when the sheet is back.
    /// </summary>
    [Fact]
    public async Task A_sheet_excluded_from_the_document_is_neither_counted_nor_shown()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            First, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        try
        {
            var rowKey = await PrepareAsync(builder, doc, yearLayout: true, shared: true, Later);
            await using (var db = builder.CreateContext())
            {
                // Another sheet stays in the document.
                var other = new SheetDef(
                    doc.TemplateVersionId, EcrCode.Create($"WVX{Guid.NewGuid():N}"[..14]),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "test other sheet" }), 2);
                db.SheetDefs.Add(other);
                await db.SaveChangesAsync();
                db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, other.Id));
                await db.SaveChangesAsync();
            }

            await ObserveAsync(builder, doc, rowKey, "7.5", new WaitingBlocker(doc.SheetDefId, null, [Later], true));
            // The list gives the number of a year only to a reader without limits by month (HidesInSomeMonth).
            var decider = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true, wholeProject: true);
            using var app = CreateApp(routing: false);
            using var client = await SignInAsync(app, decider);

            async Task<(int InDocument, string InList, int InSummary)> ReadAsync()
            {
                var issues = (await GetJsonAsync(app, client, $"/api/v1/documents/{doc.DocumentId}/calculation-issues?periodKey={First}&year=true"))
                    .GetProperty("waitingValues");
                var row = (await GetJsonAsync(app, client, $"/api/v1/documents?limit=200&year={First / 100}"))
                    .GetProperty("items").EnumerateArray().Single(d => d.GetProperty("id").GetInt64() == doc.DocumentId);
                var summary = await GetJsonAsync(app, client, $"/api/v1/documents/summary?year={First / 100}");
                return (
                    issues.ValueKind == JsonValueKind.Array ? issues.GetArrayLength() : 0,
                    row.GetProperty("warningCount").GetRawText(),
                    summary.GetProperty("withIssues").GetInt32());
            }

            async Task IncludeAsync(bool included)
            {
                await using var db = builder.CreateContext();
                Assert.Equal(1, await db.DocumentSheets.Where(s => s.DocumentId == doc.DocumentId && s.SheetDefId == doc.SheetDefId)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsIncluded, included)));
            }

            Assert.Equal((1, "1", 1), await ReadAsync());
            await IncludeAsync(false);
            // Nothing else was ever found in this document: the list has no number for it.
            Assert.Equal((0, "null", 0), await ReadAsync());
            await IncludeAsync(true);
            Assert.Equal((1, "1", 1), await ReadAsync());
        }
        finally
        {
            await using var db = builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// Values held back by two sheets: whoever may reopen one of them may leave the approved values for both. It stays in the document who
    /// decided and when, the history of both sheets says it, and whoever may reopen the other sheet may take it back while it is approved.
    /// The number is not written while one of the sheets is still approved.
    /// </summary>
    [Fact]
    public async Task One_of_several_approvers_may_leave_the_values_and_another_may_take_it_back()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            First, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        try
        {
            var rowKey = await PrepareAsync(builder, doc, yearLayout: true, shared: true, Later);
            int otherSheet;
            await using (var db = builder.CreateContext())
            {
                var other = new SheetDef(
                    doc.TemplateVersionId, EcrCode.Create($"WVO{Guid.NewGuid():N}"[..14]),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "test other sheet" }), 2);
                db.SheetDefs.Add(other);
                await db.SaveChangesAsync();
                otherSheet = other.Id;
                db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, otherSheet));
                var state = new ApprovalState(doc.DocumentId, otherSheet, Later);
                state.Submit(userId: 1, Approved.AddHours(-1));
                state.Approve(userId: 1, Approved);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
            }

            await ObserveAsync(
                builder, doc, rowKey, "7.5", new WaitingBlocker(doc.SheetDefId, null, [Later], true), new WaitingBlocker(otherSheet, null, [Later], true));
            var first = await AddUserAsync(builder, doc, GrantLevel.Read, mayReopen: true, approvesSheet: doc.SheetDefId);
            var second = await AddUserAsync(builder, doc, GrantLevel.Read, mayReopen: true, approvesSheet: otherSheet);
            using var app = CreateApp(routing: false);
            using var ofFirst = await SignInAsync(app, first);
            using var ofSecond = await SignInAsync(app, second);

            async Task<JsonElement> IssueAsync(HttpClient client)
                => Assert.Single(
                    (await GetJsonAsync(app, client, $"/api/v1/documents/{doc.DocumentId}/calculation-issues?periodKey={First}&year=true"))
                    .GetProperty("waitingValues").EnumerateArray());
            async Task<HttpStatusCode> DecideAsync(HttpClient client, int sheet, string stamp, bool left)
                => (await client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{doc.DocumentId}/waiting-values/decision", UriKind.Relative),
                    new { sheetDefId = sheet, periodKey = Later, stamp, left })).StatusCode;

            var issue = await IssueAsync(ofFirst);
            Assert.Equal(2, issue.GetProperty("blocking").GetArrayLength());
            var stamp = issue.GetProperty("stamp").GetString()!;
            Assert.Equal(HttpStatusCode.Forbidden, await DecideAsync(ofFirst, otherSheet, stamp, left: true));
            Assert.Equal(HttpStatusCode.NoContent, await DecideAsync(ofFirst, doc.SheetDefId, stamp, left: true));

            // Everybody still sees it, as decided.
            issue = await IssueAsync(ofSecond);
            Assert.Equal((true, first.Name), (issue.GetProperty("left").GetBoolean(), issue.GetProperty("leftBy").GetString()));
            Assert.NotEqual(JsonValueKind.Null, issue.GetProperty("leftAt").ValueKind);
            Assert.Equal((DocumentStatus.Approved, 3m), await StateAndNumberAsync(builder, doc, Later));

            Assert.Equal(HttpStatusCode.NoContent, await DecideAsync(ofSecond, otherSheet, issue.GetProperty("stamp").GetString()!, left: false));
            issue = await IssueAsync(ofFirst);
            Assert.Equal(("Waiting", false), (issue.GetProperty("state").GetString(), issue.GetProperty("left").GetBoolean()));
            await using (var db = builder.CreateContext())
            {
                var history = await db.ApprovalEvents.AsNoTracking()
                    .Where(e => e.DocumentId == doc.DocumentId && e.Action == ApprovalAction.WaitingValuesDecided)
                    .Select(e => new { e.SheetDefId, e.Reason }).ToListAsync();
                Assert.Equal(
                    new[] { doc.SheetDefId, otherSheet }.SelectMany(s => new[] { (s, "leftAsApproved=1"), (s, "leftTakenBack=1") }).Order(),
                    history.Select(e => (e.SheetDefId, e.Reason!)).Order());

                // One sheet reopened is not enough for the number of the source: the other one still holds it.
                await db.ApprovalStates.Where(a => a.DocumentId == doc.DocumentId && a.SheetDefId == doc.SheetDefId)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, DocumentStatus.Draft).SetProperty(a => a.ReopenedAt, DateTime.UtcNow)
                        .SetProperty(a => a.ReopenedByUserId, 1).SetProperty(a => a.ReopenReason, "test"));
            }

            issue = await IssueAsync(ofFirst);
            Assert.Equal(
                ("Waiting", otherSheet),
                (issue.GetProperty("state").GetString(), Assert.Single(issue.GetProperty("blocking").EnumerateArray()).GetProperty("sheetDefId").GetInt32()));
        }
        finally
        {
            await using var db = builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The approved number stays what it was when a value of the source begins to wait, when it is left as approved, and when that is taken
    /// back. The cell itself is read after each step: the issues would say only that the decision is over.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_approved_number_is_the_same_after_every_step(bool shared)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            First, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed,
            layoutKind: shared ? TableLayoutKind.MonthsInColumns : TableLayoutKind.PerPeriodInstance, monthColumns: shared ? 12 : 0);
        try
        {
            var month = shared ? Later : First;
            var rowKey = await PrepareAsync(builder, doc, yearLayout: shared, shared, month);
            var decider = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true);
            await ObserveAsync(builder, doc, rowKey, "7.5", new WaitingBlocker(doc.SheetDefId, null, [month], shared));
            Assert.Equal((DocumentStatus.Approved, 3m), await StateAndNumberAsync(builder, doc, month));

            using var app = CreateApp(routing: false);
            using var client = await SignInAsync(app, decider);
            var issue = Assert.Single(
                (await GetJsonAsync(app, client, $"/api/v1/documents/{doc.DocumentId}/calculation-issues?periodKey={month}"))
                .GetProperty("waitingValues").EnumerateArray());
            var stamp = issue.GetProperty("stamp").GetString()!;
            foreach (var left in new[] { true, false })
            {
                var done = await client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{doc.DocumentId}/waiting-values/decision", UriKind.Relative),
                    new { sheetDefId = doc.SheetDefId, periodKey = month, stamp, left });
                Assert.True(done.StatusCode == HttpStatusCode.NoContent, $"{done.StatusCode}: {app.ErrorsText}");
                Assert.Equal((DocumentStatus.Approved, 3m), await StateAndNumberAsync(builder, doc, month));
            }
        }
        finally
        {
            await using var db = builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The whole way through the queue of the application: a number is collected for an approved month and waits; the month is reopened
    /// by a person, and the jobs of that alone bring the number into the cell and take the line away.
    /// </summary>
    [Fact]
    public async Task A_collected_number_waits_and_the_reopening_of_the_month_brings_it_into_the_cell()
    {
        const int january = 202601;
        var fromUtc = new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc); // the first midnight of the site (+05:00)
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(january, columnCount: 2, rowCount: 1);
        var tag = Guid.NewGuid().ToString("N")[..10];
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        db.CellValues.Add(new CellValue(
            new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = 3m }));
        var source = new DataSource(
            EcrCode.Create($"WvSrc{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "test source" }),
            ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"WvEnt{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        var map = EntityFieldMap.ToColumn(entity.Id, "Value", doc.ColumnDefIds[1]);
        map.SetMaterialization(
            await db.TableRows.Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync(), AggregationKind.Sum);
        db.EntityFieldMaps.Add(map);
        (await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId)).AdvanceTo(PeriodState.Open, Approved);
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, january);
        state.Submit(userId: 1, Approved.AddHours(-1));
        state.Approve(userId: 1, Approved);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        var collected = new CollectionStore(db, new TestClock(DateTime.UtcNow));
        var run = await collected.StartRunAsync(entity.Id, fromUtc, fromUtc.AddDays(31), false, null, CancellationToken.None);
        await collected.UpsertRawPointsAsync(
            run, entity.Id,
            [
                new SourceDataPoint("Value", fromUtc.AddDays(9), 3m, null, null, "Good"),
                new SourceDataPoint("Value", fromUtc.AddDays(10), 4m, null, null, "Good"),
            ],
            CancellationToken.None);

        async Task<(decimal? Number, string Waiting)> SeenAsync()
        {
            await using var read = builder.CreateContext();
            return (
                await read.CellValues.Where(v => v.PeriodKeyValue == january && v.TableRowId == doc.RowIds[0] && v.ColumnDefId == doc.ColumnDefIds[1])
                    .Select(v => v.ValueNumeric).SingleAsync(),
                string.Join(';', await read.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).Select(w => w.Value).ToListAsync()));
        }

        async Task UntilAsync((decimal?, string) wanted, EcrApiFactory app)
        {
            var until = DateTime.UtcNow.AddMinutes(2);
            while (await SeenAsync() != wanted && DateTime.UtcNow < until)
            {
                await Task.Delay(200);
            }

            var seen = await SeenAsync();
            Assert.True(seen == wanted, $"wanted {wanted}, seen {seen}; {app.ErrorsText}");
        }

        try
        {
            var decider = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true, wholeProject: true);
            using var app = CreateApp(routing: false);
            using var client = await SignInAsync(app, decider);

            string job;
            await using (var scope = app.Services.CreateAsyncScope())
            {
                job = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IMaterializeCollectedDataJob>(
                    $"wv-{tag}",
                    new MaterializeTask(
                        entity.Id, doc.ProjectId, doc.DocumentId, doc.TableInstanceId, january, fromUtc, fromUtc.AddDays(31)),
                    CancellationToken.None);
            }

            await UntilAsync((3m, "7"), app);
            for (var until = DateTime.UtcNow.AddMinutes(1);
                 await db.JobProgresses.AsNoTracking().AnyAsync(j => j.JobId == job && (j.State == "Queued" || j.State == "Running"));
                 await Task.Delay(200))
            {
                Assert.True(DateTime.UtcNow < until, $"{job} is still running: {app.ErrorsText}");
            }

            using var reopened = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{doc.DocumentId}/reopen", UriKind.Relative),
                new { sheetDefId = doc.SheetDefId, periodKey = january, reason = "correction" });
            Assert.True(reopened.IsSuccessStatusCode, $"{reopened.StatusCode}: {await reopened.Content.ReadAsStringAsync()} {app.ErrorsText}");
            await UntilAsync((7m, string.Empty), app);
        }
        finally
        {
            await db.RawDataPoints.Where(p => p.SourceEntityId == entity.Id).ExecuteDeleteAsync();
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The source brings another value after the request has read the list and before the decision is saved: the stamp still fits, so only the
    /// comparison of each value as it is saved sees it. Nothing is decided, and the history says nothing.
    /// </summary>
    [Fact]
    public async Task A_value_brought_while_the_decision_is_being_saved_is_not_decided()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            First, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.PerPeriodInstance);
        try
        {
            var rowKey = await PrepareAsync(builder, doc, yearLayout: false, shared: false, First);
            var decider = await AddUserAsync(builder, doc, GrantLevel.Approve, mayReopen: true);
            var blocker = new WaitingBlocker(doc.SheetDefId, null, [First], false);
            await ObserveAsync(builder, doc, rowKey, "7.5", blocker);

            var fired = 0;
            using var app = CreateApp(routing: false);
            using var racing = app.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
                services.AddScoped(sp => RacingStore.Over(
                    ActivatorUtilities.CreateInstance<WaitingValueStore>(sp),
                    async () =>
                    {
                        if (Interlocked.Exchange(ref fired, 1) == 0)
                        {
                            await ObserveAsync(builder, doc, rowKey, "8", blocker);
                        }
                    }))));
            using var client = racing.CreateClient();
            var login = await client.PostAsJsonAsync(
                new Uri("/api/v1/login/local", UriKind.Relative), new { userName = decider.Name, password = decider.Password });
            Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

            var url = $"/api/v1/documents/{doc.DocumentId}/calculation-issues?periodKey={First}";
            var stamp = Assert.Single((await GetJsonAsync(app, client, url)).GetProperty("waitingValues").EnumerateArray())
                .GetProperty("stamp").GetString()!;
            await RefusedAsync(
                await client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{doc.DocumentId}/waiting-values/decision", UriKind.Relative),
                    new { sheetDefId = doc.SheetDefId, periodKey = First, stamp, left = true }),
                "waitingSourceChanged");
            Assert.Equal(1, fired);

            await using (var db = builder.CreateContext())
            {
                var line = Assert.Single(await db.WaitingCellValues.AsNoTracking().Where(w => w.DocumentId == doc.DocumentId).ToListAsync());
                Assert.Equal(("8", (DateTime?)null, (string?)null), (line.Value, line.LeftAt, line.LeftApproved));
                Assert.False(await db.ApprovalEvents.AsNoTracking()
                    .AnyAsync(e => e.DocumentId == doc.DocumentId && e.Action == ApprovalAction.WaitingValuesDecided));
            }

            Assert.Equal((DocumentStatus.Approved, 3m), await StateAndNumberAsync(builder, doc, First));
            var issue = Assert.Single((await GetJsonAsync(app, client, url)).GetProperty("waitingValues").EnumerateArray());
            Assert.False(issue.GetProperty("left").GetBoolean());
        }
        finally
        {
            await using var db = builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
            await db.WaitingCellValues.Where(w => w.DocumentId == doc.DocumentId).ExecuteDeleteAsync();
        }
    }

    /// <summary>The store of waiting values with a step just before it saves a decision.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from this type at run time, so it can't be sealed.
    private class RacingStore : System.Reflection.DispatchProxy
#pragma warning restore CA1852
    {
        private IWaitingValueStore _inner = null!;
        private Func<Task> _before = null!;

        public static IWaitingValueStore Over(IWaitingValueStore inner, Func<Task> before)
        {
            var proxy = Create<IWaitingValueStore, RacingStore>();
            var racing = (RacingStore)(object)proxy;
            racing._inner = inner;
            racing._before = before;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IWaitingValueStore.LeaveAsync))
            {
                Task.Run(_before).GetAwaiter().GetResult();
            }

            return targetMethod.Invoke(_inner, args);
        }
    }

    private static async Task RefusedAsync(HttpResponseMessage response, string why)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, text);
        Assert.Contains($"err.ECR-DOC-0409.{why}", text, StringComparison.Ordinal);
    }

    /// <summary>The month was reopened, given this number and approved again (the approval ends decisions, see ApproveSheetHandler).</summary>
    private static async Task ApprovedAgainAsync(TestDocumentBuilder builder, TestDocument doc, decimal number, DateTime at)
    {
        await using var db = builder.CreateContext();
        await db.CellValues.Where(v => v.PeriodKeyValue == First && v.TableRowId == doc.RowIds[0] && v.ColumnDefId == doc.ColumnDefIds[0])
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.ValueNumeric, number));
        await db.ApprovalStates.Where(a => a.DocumentId == doc.DocumentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ApprovedAt, at));
        await new WaitingValueStore(db).EndDecisionsAsync(doc.DocumentId, CancellationToken.None);
    }

    private static async Task<string> PrepareAsync(TestDocumentBuilder builder, TestDocument doc, bool yearLayout, bool shared, int month)
    {
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        if (yearLayout)
        {
            var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
            db.Entry(version).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
        }

        if (shared)
        {
            for (var m = 2; m <= 12; m++)
            {
                db.Periods.Add(new Period(
                    doc.ProjectId, new PeriodKey((First / 100 * 100) + m), (byte)m, new DateOnly(First / 100, m, 1),
                    new DateOnly(First / 100, m, DateTime.DaysInMonth(First / 100, m))));
            }
        }

        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(First), doc.RowIds[0], doc.ColumnDefIds[0]), doc.TableDefId, new CellValueData { ValueNumeric = 3m }));
        await db.SaveChangesAsync();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Approved);
        }

        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, month);
        state.Submit(userId: 1, Approved.AddHours(-1));
        state.Approve(userId: 1, Approved);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        return await db.TableRows.Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
    }

    /// <summary>What a run of a source records when the month holds the value back.</summary>
    private static async Task ObserveAsync(TestDocumentBuilder builder, TestDocument doc, string rowKey, string number, params WaitingBlocker[] blockers)
    {
        await using var db = builder.CreateContext();
        var stored = await db.WaitingCellValues.AsNoTracking().Where(w => w.DocumentId == doc.DocumentId).ToListAsync();
        var plan = WaitingValuePlan.Of(
            stored,
            new WaitingValueWrite(
                doc.DocumentId, doc.TableDefId, doc.TableInstanceId, First, WaitingValueOrigin.Collection,
                [
                    new WaitingCellOutcome(
                        new WaitingCellAddress(rowKey, doc.ColumnDefIds[0]), WaitingCellResult.Held, WaitingValueReason.ApprovedMonth, number,
                        blockers, 7001, 7002),
                ]),
            DateTime.UtcNow);
        await new WaitingValueStore(db).SaveAsync(plan, CancellationToken.None);
    }

    private static async Task<(DocumentStatus Status, decimal? Number)> StateAndNumberAsync(TestDocumentBuilder builder, TestDocument doc, int month)
    {
        await using var db = builder.CreateContext();
        return (
            await db.ApprovalStates.Where(a => a.DocumentId == doc.DocumentId && a.SheetDefId == doc.SheetDefId && a.PeriodKey == month).Select(a => a.Status).SingleAsync(),
            await db.CellValues.Where(v => v.PeriodKeyValue == First && v.TableRowId == doc.RowIds[0] && v.ColumnDefId == doc.ColumnDefIds[0])
                .Select(v => v.ValueNumeric).SingleAsync());
    }

    private static async Task<(string Name, string Password)> AddUserAsync(
        TestDocumentBuilder builder, TestDocument doc, GrantLevel level, bool mayReopen, bool wholeProject = false, int? approvesSheet = null)
    {
        var name = $"test_wv_{Guid.NewGuid():N}"[..24];
        var password = $"T{Guid.NewGuid():N}!a1";
        await using var db = builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"TWV{Guid.NewGuid():N}"[..14]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "test waiting values" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        if (mayReopen)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, "Document.Reopen"));
        }

        var assignment = new RoleAssignment(role.Id, user.Id, null);
        if (!wholeProject)
        {
            assignment.SetScope(RoleAssignmentScope.Create(
                [doc.ProjectId], periodFrom: new PeriodKey(First), periodTo: new PeriodKey((First / 100 * 100) + 12)));
        }

        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, level));
        if (approvesSheet is { } sheet)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Sheet, sheet, GrantLevel.Approve));
        }

        await db.SaveChangesAsync();
        return (name, password);
    }

    private EcrApiFactory CreateApp(bool routing, TimeSpan? templateWindow = null)
    {
        Environment.SetEnvironmentVariable(FlagVariable, routing ? "true" : "false");
        try
        {
            // The host reads the variable when it starts: here, not at the first request.
            var app = new EcrApiFactory(sql, revisionWindow: templateWindow);
            using var warm = app.CreateClient();
            return app;
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, (string Name, string Password) user)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = user.Name, password = user.Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static async Task<JsonElement> GetJsonAsync(EcrApiFactory app, HttpClient client, string url)
    {
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{url}: {(int)response.StatusCode}\n{text}\n{app.ErrorsText}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
