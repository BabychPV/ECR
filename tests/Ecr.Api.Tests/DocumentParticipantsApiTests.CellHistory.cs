// tests/Ecr.Api.Tests/DocumentParticipantsApiTests.CellHistory.cs
using System.Diagnostics;
using System.Net;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The history of one cell for a participant of the document (D-443): the same document and the same tables as the grid gives, nothing wider.
/// </summary>
public sealed partial class DocumentParticipantsApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-443")]
    public async Task A_participant_reads_the_history_of_a_cell_of_the_table_given()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var given = await ChangedCellAsync(s, s.DocumentId, s.TableInstance1).ConfigureAwait(true);
        var notGiven = await ChangedCellAsync(s, s.DocumentId, s.TableInstance2).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, s.Manager.UserName).ConfigureAwait(true);
        using (var before = await SignedInAsync(app, s.Stranger.UserName).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await before.GetAsync(HistoryUri(s.DocumentId, given)).ConfigureAwait(true)).StatusCode);
        }

        var assignment = await JsonAsync(
            await PostAsync(manager, s, Grant(s.SheetCode1, s.TableCode1, s.Stranger.Id, "Read")).ConfigureAwait(true),
            HttpStatusCode.OK, app).ConfigureAwait(true);
        using var participant = await SignedInAsync(app, s.Stranger.UserName).ConfigureAwait(true);

        Assert.Equal(1, await CountAsync(app, participant, s.DocumentId, given).ConfigureAwait(true));

        // A cell of a table that is not given: the answer of a cell nobody has changed.
        Assert.Equal(0, await CountAsync(app, participant, s.DocumentId, notGiven).ConfigureAwait(true));

        // Another document of the project, and the journal of the document as a whole: as before.
        Assert.Equal(HttpStatusCode.Forbidden, (await participant.GetAsync(HistoryUri(s.OtherDocumentId, given)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await participant.GetAsync(HistoryUri(s.DocumentId, cell: null)).ConfigureAwait(true)).StatusCode);

        // Taken back: at once.
        Assert.Equal(HttpStatusCode.NoContent, (await manager.DeleteAsync(
            new Uri($"{AssignmentsUri(s)}/{Num(assignment.GetProperty("id").GetInt64())}", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await participant.GetAsync(HistoryUri(s.DocumentId, given)).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-443")]
    public async Task What_a_role_denies_stays_denied_in_the_history_of_a_cell()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var first = await ChangedCellAsync(s, s.DocumentId, s.TableInstance1).ConfigureAwait(true);
        var second = await ChangedCellAsync(s, s.DocumentId, s.TableInstance2).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, s.Manager.UserName).ConfigureAwait(true);
        await JsonAsync(
            await PostAsync(manager, s, Grant(null, null, s.SheetDenied.Id, "Read")).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);

        using (var sheetDenied = await SignedInAsync(app, s.SheetDenied.UserName).ConfigureAwait(true))
        {
            Assert.Equal(0, await CountAsync(app, sheetDenied, s.DocumentId, first).ConfigureAwait(true));
            Assert.Equal(1, await CountAsync(app, sheetDenied, s.DocumentId, second).ConfigureAwait(true));
        }

        var given = await PostAsync(manager, s, Grant(s.SheetCode1, null, s.ProjectDenied.Id, "Read")).ConfigureAwait(true);
        await JsonAsync(given, HttpStatusCode.OK, app).ConfigureAwait(true);
        using var projectDenied = await SignedInAsync(app, s.ProjectDenied.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, (await projectDenied.GetAsync(HistoryUri(s.DocumentId, first)).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-443")]
    public async Task A_grant_in_one_document_says_nothing_of_the_history_in_another()
    {
        // The person has a grant on the project, so both documents are theirs to open, but no role with the right to view: the right comes
        // from the grant in the first document alone.
        var s = await ArrangeAsync().ConfigureAwait(true);
        var cell = await ChangedCellAsync(s, s.DocumentId, s.TableInstance1).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.RolePermissions
                .Where(p => db.RoleAssignments.Any(a => a.UserId == s.Writer.Id && a.RoleId == p.RoleId))
                .ExecuteDeleteAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, s.Manager.UserName).ConfigureAwait(true);
        await JsonAsync(
            await PostAsync(manager, s, Grant(null, null, s.Writer.Id, "Read")).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        using var writer = await SignedInAsync(app, s.Writer.UserName).ConfigureAwait(true);

        Assert.Equal(1, await CountAsync(app, writer, s.DocumentId, cell).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.Forbidden, (await writer.GetAsync(HistoryUri(s.OtherDocumentId, cell)).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-443")]
    public async Task A_column_a_role_denies_has_no_history_for_a_participant()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var shown = await ChangedCellAsync(s, s.DocumentId, s.TableInstance1).ConfigureAwait(true);
        var denied = await ChangedCellAsync(s, s.DocumentId, s.TableInstance1, column: 1).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var role = await db.RoleAssignments.Where(a => a.UserId == s.Stranger.Id).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.ResourceGrants.Add(new Ecr.Domain.Entities.Security.ResourceGrant(
                role, Ecr.Domain.Enums.ResourceKind.Column, denied.ColumnDefId, Ecr.Domain.Enums.GrantLevel.None, isDeny: true));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, s.Manager.UserName).ConfigureAwait(true);
        await JsonAsync(
            await PostAsync(manager, s, Grant(null, null, s.Stranger.Id, "Read")).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        using var participant = await SignedInAsync(app, s.Stranger.UserName).ConfigureAwait(true);

        Assert.Equal(1, await CountAsync(app, participant, s.DocumentId, shown).ConfigureAwait(true));
        Assert.Equal(0, await CountAsync(app, participant, s.DocumentId, denied).ConfigureAwait(true));
    }

    /// <summary>A role opens the history with the commands it always took; a grant adds the reading of what is given, a fixed number.</summary>
    [Theory]
    [InlineData(false, 12)]
    [InlineData(true, 23)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-443")]
    public async Task The_history_of_a_cell_costs_a_role_no_more_commands_than_before(bool asParticipant, int most)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var cell = await ChangedCellAsync(s, s.DocumentId, s.TableInstance1).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql, revisionWindow: TimeSpan.FromMinutes(10));
        using var manager = await SignedInAsync(app, s.Manager.UserName).ConfigureAwait(true);
        await JsonAsync(
            await PostAsync(manager, s, Grant(null, null, s.Stranger.Id, "Read")).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        using var client = await SignedInAsync(app, (asParticipant ? s.Stranger : s.Author).UserName).ConfigureAwait(true);

        // The first request reads the profile and the template.
        Assert.Equal(1, await CountAsync(app, client, s.DocumentId, cell).ConfigureAwait(true));
        var trace = ActivityTraceId.CreateRandom();
        var commands = 0;
        using (new SqlClientCommandCounter(new CommandTally(), _ =>
        {
            if (Activity.Current?.TraceId == trace)
            {
                Interlocked.Increment(ref commands);
            }

            return false;
        }))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, HistoryUri(s.DocumentId, cell));
            request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
            using var response = await client.SendAsync(request).ConfigureAwait(true);
            Assert.True(response.IsSuccessStatusCode, app.ErrorsText);
        }

        Assert.InRange(commands, 1, most);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Scenario s, object grant)
        => System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(client, AssignmentsUri(s), grant);

    private static async Task<int> CountAsync(EcrApiFactory app, HttpClient client, long documentId, Cell cell)
    {
        var page = await JsonAsync(await client.GetAsync(HistoryUri(documentId, cell)).ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);
        var shown = page.GetProperty("items").EnumerateArray().Count();
        Assert.Equal(shown, page.GetProperty("totalCount").GetInt32());
        return shown;
    }

    private static Uri HistoryUri(long documentId, Cell? cell)
    {
        var now = DateTime.UtcNow;
        var window = string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"from={now.AddDays(-1):yyyy-MM-ddTHH:mm:ssZ}&to={now.AddDays(1):yyyy-MM-ddTHH:mm:ssZ}");
        var address = cell is null ? string.Empty : $"&rowKey={Uri.EscapeDataString(cell.RowKey)}&columnDefId={Num(cell.ColumnDefId)}";
        return new Uri($"/api/v1/audit/cells?{window}&documentId={Num(documentId)}{address}", UriKind.Relative);
    }

    /// <summary>A cell of the first row of the table, with one change in the journal.</summary>
    private async Task<Cell> ChangedCellAsync(Scenario s, long documentId, long tableInstanceId, int column = 0)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var row = await db.TableRows.Where(r => r.TableInstanceId == tableInstanceId).OrderBy(r => r.Ordinal)
            .Select(r => new { r.Id, r.RowKeyValue }).FirstAsync().ConfigureAwait(false);
        var columnDefId = await db.ColumnDefs
            .Where(c => db.TableInstances.Any(i => i.Id == tableInstanceId && i.TableDefId == c.TableDefId))
            .OrderBy(c => c.Id).Select(c => c.Id).Skip(column).FirstAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            VALUES (SYSUTCDATETIME(), {s.PeriodKey}, {documentId}, {row.Id}, {row.RowKeyValue}, {columnDefId}, N'1', N'2', {s.Author.Id}, N'UserEdit', 0)
            """).ConfigureAwait(false);
        return new Cell(row.RowKeyValue, columnDefId);
    }

    private sealed record Cell(string RowKey, int ColumnDefId);
}
