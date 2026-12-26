// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.ApproveOutdated.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A sheet whose number got out of date after its submission is approved only by a person who was told so and confirms it.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The dialog and the refusal without a confirmation carry the same facts; a confirmation of older facts is refused; the confirmed
    /// approval goes through, stays in the history with what was known, and changes no number.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task An_outdated_sheet_is_approved_only_with_a_confirmation_of_what_changed()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var submitted = await WorkflowAsync(
            approver, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
        Assert.True((await OutOfDateAsync(approver, s).ConfigureAwait(true)).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined);

        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 6m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);

        // A script or an old client: no confirmation, so nothing is approved.
        var refused = await ApproveAsync(approver, s, null).ConfigureAwait(true);
        Assert.True(refused.Status == HttpStatusCode.Conflict, $"{(int)refused.Status} {refused.Body}");
        Assert.Contains("err.ECR-DOC-0409.approvalOutOfDate\"", refused.Body, StringComparison.Ordinal);

        var shown = await OutOfDateAsync(approver, s).ConfigureAwait(true);
        var change = Assert.Single(shown.GetProperty("changes").EnumerateArray());
        Assert.Equal(b.Document.SheetDefId, change.GetProperty("sheetDefId").GetInt32());
        Assert.Equal(s.PeriodKey, change.GetProperty("periodKey").GetInt32());
        Assert.False(string.IsNullOrEmpty(change.GetProperty("changedBy").GetString()));
        var older = shown.GetProperty("hash").GetString();
        Assert.Contains(older!, refused.Body, StringComparison.Ordinal);

        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 7m).ConfigureAwait(true);
        var changed = await ApproveAsync(approver, s, older).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, changed.Status);
        Assert.Contains("err.ECR-DOC-0409.approvalOutOfDateChanged", changed.Body, StringComparison.Ordinal);

        var now = (await OutOfDateAsync(approver, s).ConfigureAwait(true)).GetProperty("hash").GetString();
        var approved = await ApproveAsync(approver, s, now).ConfigureAwait(true);
        Assert.True(approved.Status == HttpStatusCode.NoContent, approved.Body);

        Assert.Equal(40m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        await using var db = s.Builder.CreateContext();
        var kept = await db.ApprovalEvents.AsNoTracking()
            .SingleAsync(e => e.DocumentId == s.Document.DocumentId && e.Action == ApprovalAction.Approve).ConfigureAwait(true);
        Assert.StartsWith("outOfDate=", kept.Reason, StringComparison.Ordinal);
        var record = JsonDocument.Parse(kept.Reason!["outOfDate=".Length..]).RootElement;
        Assert.Equal(1, record.GetProperty("n").GetInt32());
        Assert.Equal(b.Document.SheetDefId, record.GetProperty("s")[0].GetProperty("i").GetInt32());
    }

    /// <summary>
    /// "The number stays as it is and so does its mark": the next recalculation of the document leaves the approved sheet out, and the month still
    /// says that its number is not of today's data. The value put back is what the number was made from, and the mark goes.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated-mark-stays")]
    public async Task The_mark_of_an_approval_with_old_numbers_outlives_the_next_recalculation()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        using var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);
        var submitted = await WorkflowAsync(
            approver, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 6m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        var hash = (await OutOfDateAsync(approver, s).ConfigureAwait(true)).GetProperty("hash").GetString();
        var approved = await ApproveAsync(approver, s, hash).ConfigureAwait(true);
        Assert.True(approved.Status == HttpStatusCode.NoContent, approved.Body);

        var kept = await StaleAfterRecalculationAsync().ConfigureAwait(true);
        Assert.Equal(40m, Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Value);
        Assert.True(kept is [var only] && only == $"{s.PeriodKey}:approved:False", $"months: {string.Join(", ", kept)}; {app.ErrorsText}");

        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 4m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);
        Assert.Empty(await StaleAfterRecalculationAsync().ConfigureAwait(true));

        async Task<List<string>> StaleAfterRecalculationAsync()
        {
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(false);

            // The answer of the calculation status is kept for a few seconds.
            await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
            return await StaleMonthsAsync(admin, s).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The approver may not see the sheet that changed: a number in the dialog, no name anywhere, and the approval still goes through. The
    /// approval of a person who saw it names it in the history only to those who see it.
    /// </summary>
    /// <param name="approverSees">The approver sees the changed sheet, the reader of the history doesn't.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task A_changed_sheet_the_person_may_not_see_is_only_counted(bool approverSees)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var blind = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        await HideSheetFromSubmittersAsync(s, b.Document.SheetDefId).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        if (!approverSees)
        {
            await using var db = s.Builder.CreateContext();
            var roles = await db.ResourceGrants.AsNoTracking()
                .Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == s.Document.ProjectId && g.Level == GrantLevel.Approve)
                .Select(g => g.RoleId).Distinct().ToListAsync().ConfigureAwait(true);
            db.ResourceGrants.AddRange(roles.Select(r => new ResourceGrant(r, ResourceKind.Sheet, b.Document.SheetDefId, GrantLevel.Read, isDeny: true)));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var submitted = await WorkflowAsync(
            approver, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 6m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);

        var shown = await OutOfDateAsync(approver, s).ConfigureAwait(true);
        Assert.Equal(approverSees ? 1 : 0, shown.GetProperty("changes").GetArrayLength());
        Assert.Equal(approverSees ? 0 : 1, shown.GetProperty("hiddenSheets").GetInt32());
        Assert.Equal(approverSees, shown.GetRawText().Contains("Sheet B", StringComparison.Ordinal));
        var refused = await ApproveAsync(approver, s, null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal(approverSees, refused.Body.Contains("Sheet B", StringComparison.Ordinal));
        var approved = await ApproveAsync(approver, s, shown.GetProperty("hash").GetString()).ConfigureAwait(true);
        Assert.True(approved.Status == HttpStatusCode.NoContent, approved.Body);

        foreach (var path in new[]
                 {
                     $"/api/v1/documents/{s.Document.DocumentId}/workflow/history?periodKey={s.PeriodKey}",
                     $"/api/v1/documents/{s.Document.DocumentId}/sheets/{s.Document.SheetDefId}/activity?periodKey={s.PeriodKey}",
                 })
        {
            var ofBlind = await blind.GetStringAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(true);
            Assert.Contains("outOfDate=", ofBlind, StringComparison.Ordinal);
            Assert.DoesNotContain("Sheet B", ofBlind, StringComparison.Ordinal);
            var ofApprover = await approver.GetStringAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(true);
            Assert.Equal(approverSees, ofApprover.Contains("Sheet B", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Of the changed sheet the person sees one table, and the change lies in the other. The sheet is named, but neither who changed it nor
    /// when: the refusal of a submission keeps that back too. In the dialog, the refusal and the history of a reader alike.
    /// </summary>
    /// <param name="approverSees">The approver sees the whole sheet, the reader of the history doesn't.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task A_change_in_a_table_the_person_may_not_see_has_no_person_and_no_time(bool approverSees)
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, b, u) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        await AddTableAsync(app, b).ConfigureAwait(true);
        using var partly = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        await HideTableAsync(b, s.Document.ProjectId, GrantLevel.Submit).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        if (!approverSees)
        {
            await HideTableAsync(b, s.Document.ProjectId, GrantLevel.Approve).ConfigureAwait(true);
        }

        var submitted = await WorkflowAsync(
            approver, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
        await PatchCellAsync(app, u.Worker, b, rowIndex: 0, 6m).ConfigureAwait(true);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(true);

        var shown = await OutOfDateAsync(approver, s).ConfigureAwait(true);
        var change = Assert.Single(shown.GetProperty("changes").EnumerateArray());
        Assert.Equal(b.Document.SheetDefId, change.GetProperty("sheetDefId").GetInt32());
        Assert.Equal((approverSees, approverSees), (IsSaid(change, "changedAt"), IsSaid(change, "changedBy")));
        var refused = await ApproveAsync(approver, s, null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        var inRefusal = JsonDocument.Parse(refused.Body).RootElement.GetProperty("outOfDate").GetProperty("changes")[0];
        Assert.Equal((approverSees, approverSees), (IsSaid(inRefusal, "changedAt"), IsSaid(inRefusal, "changedBy")));
        var approved = await ApproveAsync(approver, s, shown.GetProperty("hash").GetString()).ConfigureAwait(true);
        Assert.True(approved.Status == HttpStatusCode.NoContent, approved.Body);

        foreach (var path in new[]
                 {
                     $"/api/v1/documents/{s.Document.DocumentId}/workflow/history?periodKey={s.PeriodKey}",
                     $"/api/v1/documents/{s.Document.DocumentId}/sheets/{s.Document.SheetDefId}/activity?periodKey={s.PeriodKey}",
                 })
        {
            foreach (var (reader, seesAll) in new[] { (partly, false), (approver, approverSees) })
            {
                var text = await reader.GetStringAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(true);
                Assert.Contains("Sheet B", text, StringComparison.Ordinal);
                var said = text.Contains("\\u0022at\\u0022:", StringComparison.Ordinal) || text.Contains("\\\"at\\\":", StringComparison.Ordinal);
                Assert.True(said == seesAll, text);
            }
        }

        static bool IsSaid(JsonElement change, string name) => change.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;
    }

    /// <summary>
    /// November reads a common column of the year, which is kept in January. The person sees the whole sheet in November and a part of it in
    /// January, where the change was made: neither who made it nor when is told, in the dialog, the refusal and every history alike.
    /// </summary>
    /// <param name="seesJanuary">Nothing is closed in January: the person and the time are told.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task A_change_made_in_a_month_seen_in_part_has_no_person_and_no_time(bool seesJanuary)
        => await OnWorldAsync(InputPlace.CommonColumnOfTheYear, NoRecalculation.SwitchedOff, async (app, w, u) =>
        {
            var s = w.Month;
            using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(false);
            await CloseColumnInMonthAsync(s, GrantLevel.Approve, new PeriodKey(seesJanuary ? w.Edited.PeriodKey + 1 : w.Edited.PeriodKey)).ConfigureAwait(false);
            var submitted = await SubmitMonthAsync(approver, w).ConfigureAwait(false);
            Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);
            await EditInputAsync(app, u, w).ConfigureAwait(false);

            var shown = await OutOfDateAsync(approver, s).ConfigureAwait(false);
            var change = Assert.Single(shown.GetProperty("changes").EnumerateArray());
            Assert.Equal(w.Edited.PeriodKey, change.GetProperty("periodKey").GetInt32());
            var refused = await ApproveAsync(approver, s, null).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            var inRefusal = JsonDocument.Parse(refused.Body).RootElement.GetProperty("outOfDate").GetProperty("changes")[0];
            var approved = await ApproveAsync(approver, s, shown.GetProperty("hash").GetString()).ConfigureAwait(false);
            Assert.True(approved.Status == HttpStatusCode.NoContent, approved.Body);

            // A reader of the history with the rights of the approver, and what an approver who saw more left there.
            var told = new List<string> { $"dialog {IsSaid(change)}", $"refusal {IsSaid(inRefusal)}" };
            await using (var db = s.Builder.CreateContext())
            {
                var full = JsonSerializer.Serialize(new
                {
                    k = OutOfDateFacts.Changed, n = 1, h = 0,
                    s = new[] { new { i = s.Document.SheetDefId, s = "S", t = new Dictionary<string, string> { ["en"] = "S" }, m = w.Edited.PeriodKey, at = DateTime.UtcNow, by = "Person", w = "UserEdit" } },
                });
                Assert.Equal(1, await db.ApprovalEvents.Where(e => e.Reason!.StartsWith("outOfDate=") && e.DocumentId == s.Document.DocumentId)
                    .ExecuteUpdateAsync(x => x.SetProperty(e => e.Reason, "outOfDate=" + full)).ConfigureAwait(false));
            }

            foreach (var path in new[] { "workflow/history", $"sheets/{s.Document.SheetDefId}/activity" })
            {
                // The year is opened by its anchor, so the event of November comes from the list of the other months.
                foreach (var (month, year) in new[] { (s.PeriodKey, ""), (w.Edited.PeriodKey, "&year=true") })
                {
                    var text = await approver.GetStringAsync(new Uri(
                        $"/api/v1/documents/{s.Document.DocumentId}/{path}?periodKey={month}{year}", UriKind.Relative)).ConfigureAwait(false);
                    Assert.Contains("outOfDate=", text, StringComparison.Ordinal);
                    told.Add($"{path}{year} {text.Contains("Person", StringComparison.Ordinal)}");
                }
            }

            Assert.True(told.TrueForAll(t => t.EndsWith(seesJanuary.ToString(), StringComparison.Ordinal)), string.Join("; ", told));

            static bool IsSaid(JsonElement change)
                => change.TryGetProperty("changedAt", out var at) && at.ValueKind != JsonValueKind.Null;
        }).ConfigureAwait(true);

    /// <summary>One more role, for this month only, closes a common column of the sheet to everybody whose right on the project is this one.</summary>
    private static async Task CloseColumnInMonthAsync(Stand s, GrantLevel level, PeriodKey month)
    {
        await using var db = s.Builder.CreateContext();
        var users = await db.RoleAssignments.AsNoTracking()
            .Where(a => a.UserId != null && db.ResourceGrants.Any(g => g.RoleId == a.RoleId && g.ResourceKind == ResourceKind.Project
                                                                         && g.ResourceId == s.Document.ProjectId && g.Level == level))
            .Select(a => a.UserId!.Value).Distinct().ToListAsync().ConfigureAwait(false);
        var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("One month"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Column, s.Document.ColumnDefIds[0], GrantLevel.Read, isDeny: true));
        foreach (var user in users)
        {
            var assignment = new RoleAssignment(role.Id, user, principalSid: null);
            assignment.SetScope(RoleAssignmentScope.Create([s.Document.ProjectId], periodFrom: month, periodTo: month));
            db.RoleAssignments.Add(assignment);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>One more table in the sheet, which nothing reads.</summary>
    private static async Task AddTableAsync(EcrApiFactory app, Stand b)
    {
        await using var db = b.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {b.Document.TemplateVersionId};").ConfigureAwait(false);
        var table = new TableDef(
            b.Document.SheetDefId, EcrCode.Create($"TBC_{b.Document.TableDefId}"), Name("Table C"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create("VC"), Name("value"), 1, CellDataType.Decimal));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Published} WHERE Id = {b.Document.TemplateVersionId};").ConfigureAwait(false);
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMetadataCache>().InvalidateAsync(b.Document.TemplateVersionId, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Closes the first table of the sheet to everybody whose right on the project is this one.</summary>
    private static async Task HideTableAsync(Stand b, int projectId, GrantLevel level)
    {
        await using var db = b.Builder.CreateContext();
        var roles = await db.ResourceGrants.AsNoTracking()
            .Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == projectId && g.Level == level)
            .Select(g => g.RoleId).Distinct().ToListAsync().ConfigureAwait(false);
        db.ResourceGrants.AddRange(roles.Select(r => new ResourceGrant(r, ResourceKind.Table, b.Document.TableDefId, GrantLevel.Read, isDeny: true)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>A sheet with up-to-date numbers asks nothing: a script that approves as before still does.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task An_up_to_date_sheet_is_approved_without_a_question()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var (s, _, _) = await UnseenStandAsync(app, calculate: true).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View"], s, GrantLevel.Approve).ConfigureAwait(true);
        var submitted = await WorkflowAsync(
            approver, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, submitted.Body);

        var approved = await ApproveAsync(approver, s, null).ConfigureAwait(true);
        Assert.True(approved.Status == HttpStatusCode.NoContent, approved.Body);
        await using var db = s.Builder.CreateContext();
        Assert.Null((await db.ApprovalEvents.AsNoTracking()
            .SingleAsync(e => e.DocumentId == s.Document.DocumentId && e.Action == ApprovalAction.Approve).ConfigureAwait(true)).Reason);
    }

    /// <summary>
    /// However many sheets this one reads, the facts cost the same number of commands, and the approval reads one thing under the exclusive
    /// lock of the sheet, also when something was calculated or written after the facts were found.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-outdated")]
    public async Task What_the_approval_reads_under_the_lock_does_not_grow_with_the_sources()
    {
        using var app = AppWithoutAutomaticRecalculation();
        var one = await PriceAsync(app, 1).ConfigureAwait(true);
        var many = await PriceAsync(app, ManySources).ConfigureAwait(true);
        var report = $"1 source: {one}; {ManySources} sources: {many}";
        Assert.True(one.Ahead.Commands == many.Ahead.Commands, report);
        Assert.True(one.Locked.Commands == 1 && many.Locked.Commands == 1 && many.Moved.Commands == 1, report);
        // Measured with 1 and with 50 sources: 24 pages under the lock; 140 and 6,587 pages before it, where nobody waits.
        Assert.True(many.Locked.Pages <= 200 && many.Moved.Pages <= 200, report);
    }

    private const int ManySources = 12;

    private sealed record Price((int Commands, long Pages) Ahead, (int Commands, long Pages) Locked, (int Commands, long Pages) Moved);

    private async Task<Price> PriceAsync(EcrApiFactory app, int sources)
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(false);
        var all = new List<Stand>();
        for (var i = 0; i < sources; i++)
        {
            all.Add(await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(false));
        }

        var u = await SignInAllAsync(app, s).ConfigureAwait(false);
        for (var i = 0; i < sources; i++)
        {
            var b = all[i];
            var m = await CreateScriptVersionAsync(u.Author, $"B{i}").ConfigureAwait(false);
            await SaveTextAsync(u.Author, m, $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * 3;").ConfigureAwait(false);
            await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":12}""").ConfigureAwait(false);
            await PublishAsync(u.Publisher, m).ConfigureAwait(false);
        }

        var a = await CreateScriptVersionAsync(u.Author, "A").ConfigureAwait(false);
        await SaveTextAsync(
            u.Author, a,
            $"rows from {s.TableCode};\n{string.Concat(all.Select((b, i) => $"table Src{i} = {b.TableCode};\n"))}output OUT_A : t = "
            + $"{string.Join(" + ", all.Select((_, i) => $"Sum(Src{i}.OUT_B)"))};").ConfigureAwait(false);
        await AddGoldenAsync(u.Author, a, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":0}""").ConfigureAwait(false);
        await PublishAsync(u.Publisher, a).ConfigureAwait(false);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(false);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(false);
        await PatchCellAsync(app, u.Worker, all[0], rowIndex: 0, 6m).ConfigureAwait(false);
        await NothingQueuedAsync(app, u, s).ConfigureAwait(false);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        await db.Database.OpenConnectionAsync().ConfigureAwait(false);
        using var counter = new SqlClientCommandCounter(new CommandTally(), c => ReferenceEquals(c.Connection, db.Database.GetDbConnection()));
        var check = scope.ServiceProvider.GetRequiredService<OutOfDateApproval>();
        var user = await db.Users.AsNoTracking().Where(x => x.IsActive).Select(x => x.Id).FirstAsync().ConfigureAwait(false);
        var profile = await scope.ServiceProvider.GetRequiredService<IAccessDecisionService>().BuildProfileAsync(user, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(s.PeriodKey);
        OutOfDateApproval.Ahead? found = null;
        await FindAsync().ConfigureAwait(false); // Warm: the structure and the scripts are in memory.
        var ahead = await ReadsAsync(FindAsync).ConfigureAwait(false);
        Assert.NotNull(found!.Facts);
        var locked = await ReadsAsync(async () => Assert.NotNull(await EnsureAsync(found).ConfigureAwait(false))).ConfigureAwait(false);
        var older = found with { Month = found.Month with { LastInputAt = found.Month.LastInputAt?.AddMinutes(-1) } };
        var moved = await ReadsAsync(async () =>
        {
            var refusal = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => EnsureAsync(older)).ConfigureAwait(false);
            Assert.Equal(OutOfDateApproval.MovedMessageKey, refusal.Details!["messageKey"]);
        }).ConfigureAwait(false);
        return new Price(ahead, locked, moved);

        async Task FindAsync()
            => found = await check.FindAsync(profile, s.Document.DocumentId, s.Document.SheetDefId, key, CancellationToken.None).ConfigureAwait(false);

        Task<OutOfDateApproval.Judged> EnsureAsync(OutOfDateApproval.Ahead before)
            => check.EnsureConfirmedAsync(before, found!.Facts!.Hash, s.Document.DocumentId, s.Document.SheetDefId, key, CancellationToken.None);

        async Task<(int, long)> ReadsAsync(Func<Task> act)
        {
            var before = await SessionReadsAsync().ConfigureAwait(false);
            counter.Tally.Reset();
            await act().ConfigureAwait(false);
            var commands = counter.Tally.Snapshot().Total;
            return (commands, await SessionReadsAsync().ConfigureAwait(false) - before);
        }

        Task<long> SessionReadsAsync() => db.Database
            .SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    private static Task<(HttpStatusCode Status, string Body)> ApproveAsync(HttpClient client, Stand s, string? confirmed)
        => WorkflowAsync(
            client, s, "approve",
            new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, approved = true, confirmedOutOfDate = confirmed });

    private static async Task<JsonElement> OutOfDateAsync(HttpClient client, Stand s)
    {
        var page = await JsonAsync(
            await client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/sheets/{s.Document.SheetDefId}/changes-since-submission?periodKey={s.PeriodKey}",
                UriKind.Relative)).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        return page.TryGetProperty("outOfDate", out var facts) ? facts : default;
    }
}
