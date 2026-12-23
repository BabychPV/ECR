// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.RowApproved.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-row-permit-undo-approved-months: the permits of a row «from a date» are one history for all months. Added or undone in an open
/// month, a permit appeared in or vanished from an approved later one: only the opened month was asked.
/// </summary>
/// <remarks>January is open, March is approved and has the same row. A copy per month: a year sheet refuses by its own rule.</remarks>
public sealed partial class DocumentPermitHistoryTests
{
    private const string RowApprovedKey = "err.ECR-ACCS-0403.rowPermitApprovedMonths";
    private const string UndoApprovedKey = "err.ECR-ACCS-0403.rowPermitUndoApprovedMonths";
    private const int February = 202602;
    private const int March = 202603;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task A_permit_of_a_row_is_not_undone_when_an_approved_month_shows_it()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using (var added = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true))
        {
            Assert.True(added.IsSuccessStatusCode, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        await ApproveAsync(s, March).ConfigureAwait(true);
        var before = await RowsOfAsync(client, s, March).ConfigureAwait(true);
        Assert.Contains("KZ-MIDJAN", before, StringComparison.Ordinal);

        using var undo = await UndoRowAsync(client, s).ConfigureAwait(true);

        Assert.Equal(before, await RowsOfAsync(client, s, March).ConfigureAwait(true));
        await AssertApprovedAsync(undo, s, "03.2026", app, UndoApprovedKey).ConfigureAwait(true);
    }

    /// <summary>From January on it would reach March; from April on it doesn't.</summary>
    [Theory]
    [InlineData("2026-01-15", true)]
    [InlineData("2026-03-31", true)]
    [InlineData("2026-04-01", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task A_permit_of_a_row_is_added_only_after_the_approved_months(string validFrom, bool refused)
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        await ApproveAsync(s, March).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await AddRowAsync(client, s, s.MidJanId, validFrom).ConfigureAwait(true);

        if (refused)
        {
            await AssertApprovedAsync(response, s, "03.2026", app, RowApprovedKey).ConfigureAwait(true);
        }
        else
        {
            Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        Assert.Equal(refused ? 0 : 1, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    /// <summary>A copy of the sheet has rows, permits and an approval of its own.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task An_approved_copy_of_the_sheet_does_not_hold_the_permit_of_the_original()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var original = await db.DocumentSheets.FirstOrDefaultAsync(x => x.DocumentId == s.DocumentId).ConfigureAwait(true);
            if (original is null)
            {
                original = new DocumentSheet(s.DocumentId, s.Document!.SheetDefId);
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync().ConfigureAwait(true);
            var state = new ApprovalState(s.DocumentId, original.SheetDefId, March, copy.Id);
            state.Submit(s.UserId, new DateTime(2026, 11, 18, 1, 0, 0, DateTimeKind.Utc));
            state.Approve(s.UserId, new DateTime(2026, 11, 18, 2, 0, 0, DateTimeKind.Utc));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);

        Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
    }

    /// <summary>The approval of March is written but not committed when the request comes: it waits, then it is refused.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task An_approval_in_between_refuses_the_permit_of_a_row()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var approval = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
        await ApproveAsync(db, s, March).ConfigureAwait(true);

        var request = AddRowAsync(client, s, s.MidJanId, "2026-01-15");
        await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(true);
        Assert.False(request.IsCompleted, "the request did not wait for the approval");
        await approval.CommitAsync().ConfigureAwait(true);

        using var response = await request.ConfigureAwait(true);
        await AssertApprovedAsync(response, s, "03.2026", app, RowApprovedKey).ConfigureAwait(true);
        Assert.Equal(0, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// The role covers January only. It can't see March, and March still shows the permit: refused, without the month or its state.
    /// With an approved February it can see, both are said.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task An_approved_month_the_person_cannot_see_keeps_its_permit(bool alsoVisible)
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using (var full = await SignedInAsync(app, s.UserName).ConfigureAwait(true))
        using (var added = await AddRowAsync(full, s, s.MidJanId, "2026-01-15").ConfigureAwait(true))
        {
            Assert.True(added.IsSuccessStatusCode, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        await ApproveAsync(s, March).ConfigureAwait(true);
        if (alsoVisible)
        {
            await ApproveAsync(s, February).ConfigureAwait(true);
        }

        using var client = await SignedInAsync(app, await PeriodUserAsync(s, 202601, alsoVisible ? February : 202601).ConfigureAwait(true))
            .ConfigureAwait(true);
        using var undo = await UndoRowAsync(client, s).ConfigureAwait(true);

        var body = await undo.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.Equal(1, await SegmentCountAsync(s).ConfigureAwait(true));
        Assert.True(undo.StatusCode == HttpStatusCode.Forbidden, $"{undo.StatusCode}: {body}\n{app.ErrorsText}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal(
            alsoVisible ? $"{UndoApprovedKey}AndHidden" : "err.ECR-ACCS-0403.rowPermitUndoHiddenMonths",
            problem.GetProperty("messageKey").GetString());
        Assert.DoesNotContain("03.2026", body, StringComparison.Ordinal);
        Assert.Equal(alsoVisible, body.Contains("02.2026", StringComparison.Ordinal));
    }

    /// <summary>The person adds a permit and can't see the approved month: refused with the text of an addition.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task A_permit_is_not_added_over_an_approved_month_the_person_cannot_see()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        await ApproveAsync(s, March).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, await PeriodUserAsync(s, 202601, 202601).ConfigureAwait(true)).ConfigureAwait(true);

        using var response = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.Equal(0, await SegmentCountAsync(s).ConfigureAwait(true));
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal(
            "err.ECR-ACCS-0403.rowPermitHiddenMonths", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
    }

    /// <summary>The approval of March stands on a sheet that the version of March doesn't have: it can be the row's sheet, so it refuses.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task An_approval_of_an_unknown_sheet_refuses_the_permit_of_a_row()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        await ApproveAsync(s, March).ConfigureAwait(true);
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE wf.ApprovalState SET SheetDefId = {other.SheetDefId} WHERE DocumentId = {s.DocumentId}").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);

        await AssertApprovedAsync(response, s, "03.2026", app, RowApprovedKey).ConfigureAwait(true);
        Assert.Equal(0, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    /// <summary>A template version without submission and approval: an old «Approved» holds nothing, and nobody could return it to work.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task An_old_approval_of_a_version_without_approval_does_not_hold_a_permit(bool ofRow)
    {
        var s = ofRow ? await ArrangeWithMarchAsync().ConfigureAwait(true) : await ArrangeAsync(rowBase: null).ConfigureAwait(true);
        await ApproveAsync(s, ofRow ? March : 202601).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)WorkflowMode.None} WHERE Id = {s.Document!.TemplateVersionId}")
                .ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = ofRow
            ? await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)
            : await AddHeaderAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);

        Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(1, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// The dates of the permit itself change in the registry: the approved month keeps its permits and its values. The mark «the
    /// permit does not cover this month» is a hint about today's data (rule h4) and isn't compared.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-permit-undo-approved-months")]
    public async Task An_approved_month_keeps_its_permits_and_values_when_the_dates_of_a_permit_change()
    {
        var s = await ArrangeWithMarchAsync().ConfigureAwait(true);
        string registry;
        long marchTable;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var role = await db.RoleAssignments.Where(a => a.UserId == s.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.RolePermissions.Add(new RolePermission(role, "Registry.EditData"));
            await db.SaveChangesAsync().ConfigureAwait(true);
            registry = (await db.RegistryEntries.Where(e => e.Id == s.MidJanId)
                .Join(db.RegistryDefs, e => e.RegistryDefId, d => d.Id, (_, d) => d.Code).SingleAsync().ConfigureAwait(true)).ToString();
            marchTable = await db.TableInstances.Where(t => t.DocumentId == s.DocumentId && t.PeriodKeyValue == March)
                .Select(t => t.Id).SingleAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using (var added = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true))
        {
            Assert.True(added.IsSuccessStatusCode, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        await ApproveAsync(s, March).ConfigureAwait(true);
        var permits = await RowsOfAsync(client, s, March).ConfigureAwait(true);
        var cells = await CellsOfAsync(client, s, marchTable).ConfigureAwait(true);
        Assert.Contains("KZ-MIDJAN", permits, StringComparison.Ordinal);

        using var changed = await client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{registry}/entries/{s.MidJanId}/validity", UriKind.Relative),
            new { from = "2026-01-15", to = "2026-02-01" }).ConfigureAwait(true);

        Assert.True(changed.IsSuccessStatusCode, $"{await changed.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(permits, await RowsOfAsync(client, s, March).ConfigureAwait(true));
        Assert.Equal(cells, await CellsOfAsync(client, s, marchTable).ConfigureAwait(true));
    }

    /// <summary>The cells of the month's table.</summary>
    private static async Task<string> CellsOfAsync(HttpClient client, Scenario s, long tableInstanceId)
    {
        using var response = await client.GetAsync(
            new Uri($"/api/v1/documents/{s.DocumentId}/tables/{tableInstanceId}?periodKey={March}", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return string.Join('|', JsonDocument.Parse(body).RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("cells").GetRawText()));
    }

    /// <summary>A person who writes in the document in the months from..to and doesn't see the others.</summary>
    private async Task<string> PeriodUserAsync(Scenario s, int from, int to)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var name = $"prmp_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var catalog = new Role(EcrCode.Create($"PRMC_{Guid.NewGuid():N}"), Text("Permit catalog"));
        var role = new Role(EcrCode.Create($"PRMP_{Guid.NewGuid():N}"), Text("Permit history of some months"));
        db.Roles.AddRange(catalog, role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.AddRange(
            new RolePermission(catalog.Id, "Registry.View"), new RolePermission(role.Id, "Document.View"),
            new RolePermission(role.Id, "Document.Import"));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Document!.ProjectId, GrantLevel.Write));
        db.RoleAssignments.Add(new RoleAssignment(catalog.Id, user.Id, null));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create([s.Document.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        db.RoleAssignments.Add(assignment);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private async Task<Scenario> ArrangeWithMarchAsync()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(false);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var month = await builder.AddPeriodInstanceAsync(s.Document!, new PeriodKey(March)).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        foreach (var cell in await db.CellValues.AsNoTracking().Where(c => c.PeriodKeyValue == 202601 && c.TableRowId == s.RowId).ToListAsync().ConfigureAwait(false))
        {
            db.CellValues.Add(new CellValue(new CellAddress(new PeriodKey(March), month.RowIds[0], cell.ColumnDefId), cell.TableDefId, cell.ToData()));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return s;
    }

    /// <summary>The rows with a permit history as the month shows them.</summary>
    private static async Task<string> RowsOfAsync(HttpClient client, Scenario s, int period)
    {
        using var response = await client.GetAsync(new Uri($"{Base(s)}?periodKey={period}", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("rows").GetRawText();
    }

    private static Task<HttpResponseMessage> UndoRowAsync(HttpClient client, Scenario s)
        => client.PostAsJsonAsync(
            new Uri($"{Base(s)}/rows/undo", UriKind.Relative),
            new { tableInstanceId = s.TableInstanceId, rowKey = s.RowKey, columnCode = s.PermitColumnCode });
}
