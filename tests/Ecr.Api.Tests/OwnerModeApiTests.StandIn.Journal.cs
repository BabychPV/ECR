// tests/Ecr.Api.Tests/OwnerModeApiTests.StandIn.Journal.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F384 over HTTP: whom the journals name, and what a person started while in place of the owner and what comes of it after the last day.</summary>
public sealed partial class OwnerModeApiTests
{
    /// <summary>Who may approve by a role of their own approves in their own name, whatever the entry says.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task An_own_right_to_approve_names_nobody_else_in_the_log(bool mayApprove)
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        await GiveAsync(s.Supervisor, "Document.Reopen").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.Supervisor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        await StandInAsync(s, mayApprove, s.Supervisor).ConfigureAwait(true);

        await SubmitAsync(owner, s, app).ConfigureAwait(true);
        await ApproveAsync(person, s, app).ConfigureAwait(true);
        using var reopened = await ReopenAsync(person, s).ConfigureAwait(true);
        Assert.True(
            reopened.IsSuccessStatusCode, $"{reopened.StatusCode}: {await reopened.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

        Assert.Equal([(s.Supervisor.Id, (int?)null)], await LogAsync(s, ApprovalAction.Approve).ConfigureAwait(true));
        Assert.Equal([(s.Supervisor.Id, (int?)null)], await LogAsync(s, ApprovalAction.Reopen).ConfigureAwait(true));
    }

    /// <summary>Submitting needs the entry here (the person has no level of their own), so the log names the owner.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task Who_has_no_own_right_to_submit_submits_in_place_of_the_owner()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.Supervisor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        await StandInAsync(s, mayApprove: false, s.Supervisor).ConfigureAwait(true);

        await SubmitAsync(person, s, app).ConfigureAwait(true);

        Assert.Equal([(s.Supervisor.Id, s.Owner.Id)], await LogAsync(s, ApprovalAction.Submit).ConfigureAwait(true));
    }

    [Theory]
    [InlineData("validate", true)]
    [InlineData("validate", false)]
    [InlineData("return", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task The_answer_to_an_executor_names_the_owner_only_when_given_in_their_place(string answer, bool inPlace)
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var executor = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        await StandInAsync(s, mayApprove: true).ConfigureAwait(true);
        var given = await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = given.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await executor.PostAsync(Action(s, id, "fill"), null).ConfigureAwait(true)).StatusCode);

        var client = inPlace ? person : owner;
        var version = (await JsonAsync(await client.GetAsync(Assignments(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true))
            .GetProperty("assignments").EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == id).GetProperty("version").GetString();
        using var answered = await client.PostAsJsonAsync(
            Action(s, id, answer), new { baseVersion = version, reason = "check the total" }).ConfigureAwait(true);
        Assert.True(
            answered.IsSuccessStatusCode, $"{answered.StatusCode}: {await answered.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var marker = $"%\"documentId\":{Num(s.DocumentId)},%";
        var details = await db.Database.SqlQuery<string>(
                $"SELECT DetailsJson AS Value FROM aud.SecurityEvent WHERE EventType LIKE 'EditAssignment%' AND DetailsJson LIKE {marker} AND DetailsJson LIKE '%inPlaceOfUserId%'")
            .ToListAsync().ConfigureAwait(true);
        var named = JsonDocument.Parse(Assert.Single(details)).RootElement.GetProperty("inPlaceOfUserId");
        Assert.Equal(inPlace ? s.Owner.Id : (int?)null, named.ValueKind == JsonValueKind.Null ? null : named.GetInt32());
    }

    /// <summary>The history of cells keeps the author; the entry says in whose place, also when it has ended since.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task The_history_of_cells_names_the_owner_for_the_time_of_the_entry_alone()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        await GiveAsync(s.Admin, "Security.ViewAudit").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        var entry = await StandInAsync(s, mayApprove: false).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, await FillAsync(person, s, "12").ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.OK, await FillAsync(owner, s, "13").ConfigureAwait(true));
        await EndAsync(entry, s.Owner.Id).ConfigureAwait(true);

        await AssertNamedAsync(s.Owner.UserName).ConfigureAwait(true);

        // The same change, but the entry was made after it.
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.OwnerStandIns.Where(e => e.Id == entry)
                .ExecuteUpdateAsync(e => e.SetProperty(x => x.CreatedAt, DateTime.UtcNow.AddHours(1))).ConfigureAwait(true);
        }

        await AssertNamedAsync(null).ConfigureAwait(true);

        async Task AssertNamedAsync(string? name)
        {
            var from = Uri.EscapeDataString(DateTime.UtcNow.AddHours(-2).ToString("O"));
            var to = Uri.EscapeDataString(DateTime.UtcNow.AddHours(2).ToString("O"));
            var list = await JsonAsync(
                await admin.GetAsync(new Uri($"/api/v1/audit/cells?from={from}&to={to}&documentId={Num(s.DocumentId)}", UriKind.Relative))
                    .ConfigureAwait(false),
                HttpStatusCode.OK, app).ConfigureAwait(false);
            var typed = list.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("origin").GetString() != "Recalculation").ToList();
            Assert.Equal(name, NameOf(Assert.Single(typed, i => i.GetProperty("changedByUserId").GetInt32() == s.OtherAuthor.Id)));
            Assert.Null(NameOf(Assert.Single(typed, i => i.GetProperty("changedByUserId").GetInt32() == s.Owner.Id)));
        }

        static string? NameOf(JsonElement change)
            => change.TryGetProperty("inPlaceOfDisplayName", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>An entry for chosen documents names the owner in these alone, in the rows of the archive as well as in the others.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task The_history_of_cells_names_the_owner_in_the_chosen_documents_alone(bool archived)
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        var other = await ArrangeOpenAsync().ConfigureAwait(true);
        await GiveAsync(s.Admin, "Security.ViewAudit").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        var entry = await StandInAsync(s, mayApprove: false, null, s.DocumentId).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, await FillAsync(person, s, "12").ConfigureAwait(true));

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var at = DateTime.UtcNow;
        if (archived)
        {
            // Years back, as the archive is: the same change as a row of the archive, and the entry on the days about it.
            at = new DateTime(2019, 5, 10, 9, 0, 0, DateTimeKind.Utc);
            var day = DateOnly.FromDateTime(at);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO arc.AuditCellChange
                    (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                SELECT {at}, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit
                  FROM aud.CellChange
                 WHERE DocumentId = {s.DocumentId} AND ChangedByUserId = {s.OtherAuthor.Id} AND Origin <> N'Recalculation'
                """).ConfigureAwait(true));
            await db.OwnerStandIns.Where(e => e.Id == entry).ExecuteUpdateAsync(e => e
                .SetProperty(x => x.CreatedAt, at.AddDays(-2)).SetProperty(x => x.FirstDay, day.AddDays(-1)).SetProperty(x => x.LastDay, day.AddDays(1)))
                .ConfigureAwait(true);
        }

        Assert.Equal(s.Owner.UserName, await NamedAsync().ConfigureAwait(true));

        // The same entry, but for another document.
        await db.Database.ExecuteSqlAsync($"UPDATE doc.OwnerStandInDocument SET DocumentId = {other.DocumentId} WHERE StandInId = {entry}").ConfigureAwait(true);
        Assert.Null(await NamedAsync().ConfigureAwait(true));

        async Task<string?> NamedAsync()
        {
            var from = Uri.EscapeDataString(at.AddHours(-2).ToString("O"));
            var to = Uri.EscapeDataString(at.AddHours(2).ToString("O"));
            var list = await JsonAsync(
                await admin.GetAsync(new Uri($"/api/v1/audit/cells?from={from}&to={to}&documentId={Num(s.DocumentId)}", UriKind.Relative))
                    .ConfigureAwait(false),
                HttpStatusCode.OK, app).ConfigureAwait(false);
            var change = Assert.Single(
                list.GetProperty("items").EnumerateArray(),
                i => i.GetProperty("origin").GetString() != "Recalculation" && i.GetProperty("changedByUserId").GetInt32() == s.OtherAuthor.Id);
            Assert.Equal(archived, change.GetProperty("fromArchive").GetBoolean());
            return change.TryGetProperty("inPlaceOfDisplayName", out var value) ? value.GetString() : null;
        }
    }

    /// <summary>A recalculation the person asked for runs after the entry is over: it finishes, and opens nothing to the person.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task A_recalculation_that_runs_after_the_entry_finishes_and_opens_nothing()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        var entry = await StandInAsync(s, mayApprove: false).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, await FillAsync(person, s, "12").ConfigureAwait(true));
        await DocumentRecalculationWait.UntilSettledAsync(app, s.DocumentId, s.PeriodKey).ConfigureAwait(true);
        await EndAsync(entry, s.Owner.Id).ConfigureAwait(true);

        // What the queue holds of a recalculation asked for before the end.
        string job;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            job = await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
                $"{Num(s.DocumentId)}:{Num(s.PeriodKey)}",
                new RecalculationRequest(s.ProjectId, s.DocumentId, s.PeriodKey, s.OtherAuthor.Id), CancellationToken.None, s.OtherAuthor.Id)
                .ConfigureAwait(true);
        }

        await DocumentRecalculationWait.UntilSettledAsync(app, s.DocumentId, s.PeriodKey).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.Equal("Succeeded", await db.JobProgresses.Where(j => j.JobId == job).Select(j => j.State).SingleAsync().ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        Assert.False(await db.ApprovalStates.AnyAsync(a => a.DocumentId == s.DocumentId && a.Status != DocumentStatus.Draft).ConfigureAwait(true));
    }

    /// <summary>A workbook built while the entry lasted is given out only while it lasts.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F384")]
    public async Task A_workbook_is_given_out_only_while_the_entry_lasts()
    {
        var s = await ArrangeOpenAsync().ConfigureAwait(true);
        await GiveAsync(s.OtherAuthor, "Document.Export").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var person = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        var entry = await StandInAsync(s, mayApprove: false).ConfigureAwait(true);

        var export = $"standin-{Guid.NewGuid():N}";
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IExportStore>().SaveAsync(
                export, s.DocumentId, s.OtherAuthor.Id, [0x50, 0x4B, 3, 4], TimeSpan.FromHours(1), CancellationToken.None).ConfigureAwait(true);
        }

        var book = DocUri(s.DocumentId, $"/export/{export}");
        Assert.Equal(HttpStatusCode.OK, (await person.GetAsync(book).ConfigureAwait(true)).StatusCode);
        await EndAsync(entry, s.Owner.Id).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, (await person.GetAsync(book).ConfigureAwait(true)).StatusCode);
    }
}
