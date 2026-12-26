using System.Globalization;
using System.Net.Http.Json;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// What the approved sheet reads is changed, and the change takes its moment before its commit. The month is approved in between, with the number
/// of before: the moment of the change is earlier than the approval, and the month is marked all the same.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// <paramref name="meanwhile"/>: the approval ends while the change is written and not committed. Otherwise the approval is before the change:
    /// the control, the same steps give the mark.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData("version", true)]
    [InlineData("version", false)]
    [InlineData("row", true)]
    [InlineData("row", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-while-the-input-is-saved")]
    public async Task A_month_approved_while_its_input_is_being_saved_is_marked(string changed, bool meanwhile)
    {
        var version = changed == "version";
        var s = await ArrangeAsync(version ? 209909 : 209908, ["OUT_A"], [("gas", 10m), ("gas", 5m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);
        await RowsOfPeopleAsync(s).ConfigureAwait(true);
        await SubmitSecondSheetAsync(s, b).ConfigureAwait(true);

        var gate = new CommitGate();
        using var held = AppWith(gate);
        using var app = new EcrApiFactory(sql);
        var writer = await SignInAllAsync(held, s).ConfigureAwait(true);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen"], s, GrantLevel.Manage).ConfigureAwait(true);
        var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);

        // Version: 4 * 2 = 8, the new one gives 4 * 3 = 12. Row: two rows are counted, with the new one three.
        var (approved, today) = version ? (8m, 12m) : (2m, 3m);
        string Text(int factor) => version
            ? $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * {factor};"
            : $"rows from {b.TableCode};\ntable Src = {s.TableCode};\noutput OUT_B : t = Count(Src);";
        static string Expected(decimal value) => string.Create(CultureInfo.InvariantCulture, $$"""{"OUT_B":{{value}}}""");

        var m = await CreateScriptVersionAsync(u.Author, "MW").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, Text(2)).ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], Expected(approved)).ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        var next = m;
        if (version)
        {
            next = await NewVersionAsync(u.Author, m).ConfigureAwait(true);
            await SaveTextAsync(u.Author, next, Text(3)).ConfigureAwait(true);
            await AddGoldenAsync(u.Author, next, b, rowIndex: 0, value: 4m, extra: [], Expected(today)).ConfigureAwait(true);
        }

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(approved, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        async Task ChangeAsync()
        {
            if (version)
            {
                var published = await PublishVersionRawAsync(writer.Publisher, next, "2099-02-01").ConfigureAwait(false);
                Assert.True(published.Status == System.Net.HttpStatusCode.OK, published.Body);
                return;
            }

            using var response = await writer.Worker.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Document.DocumentId}/rows", UriKind.Relative),
                new { tableInstanceId = s.Document.TableInstanceId, rowKey = "ADDED" }).ConfigureAwait(false);
            Assert.True(
                response.IsSuccessStatusCode,
                $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)} {held.ErrorsText}");
        }

        var waited = false;
        if (meanwhile)
        {
            gate.HoldWhen(db => version
                ? PublishedIn(template: false, 0, next)(db)
                : db.ChangeTracker.Entries<TableRow>().Any(e => e.Entity.RowKeyValue == "ADDED"));
            var changing = ChangeAsync();
            try
            {
                Assert.Same(gate.Reached, await Task.WhenAny(gate.Reached, changing, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true));
                var approving = ApproveOverHttpAsync(approver, s, b);
                waited = await Task.WhenAny(approving, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(true) != approving;
                gate.Release();
                await approving.ConfigureAwait(true);
            }
            finally
            {
                gate.Release();
            }

            await changing.ConfigureAwait(true);
        }
        else
        {
            await ApproveOverHttpAsync(approver, s, b).ConfigureAwait(true);
            await ChangeAsync().ConfigureAwait(true);
        }

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        // The answer of the calculation status is kept for a few seconds.
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
        var stale = await StaleMonthsAsync(admin, s).ConfigureAwait(true);
        var shown = await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true);
        var moments = await MomentsAsync(s, b, version ? next : null).ConfigureAwait(true);

        // What the number would be: the same month returned to draft and calculated.
        using var returned = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction" }).ConfigureAwait(true);
        Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync().ConfigureAwait(true));
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(today, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        Assert.True(
            shown == today || stale.Exists(month => month.StartsWith($"{s.PeriodKey}:", StringComparison.Ordinal)),
            $"{(version ? "A new version of the methodology was published" : "A row of the input sheet was added")}, "
            + $"{(meanwhile ? "and the month was approved before that was committed" : "after the month was approved")}. The approved month shows "
            + $"{shown:0.##}, today it would be {today:0.##}, and nothing says so: marked months: [{string.Join(", ", stale)}]. Moment of the change "
            + $"{moments.Changed:HH:mm:ss.fff}, of the approval {moments.Approved:HH:mm:ss.fff}; the approval waited for the change: {waited}. "
            + $"{app.ErrorsText}{held.ErrorsText}");
    }

    private static async Task ApproveOverHttpAsync(HttpClient approver, Stand s, Stand b)
    {
        using var response = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/approve", UriKind.Relative),
            new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, approved = true }).ConfigureAwait(false);
        Assert.True(
            response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}");
    }

    private static async Task SubmitSecondSheetAsync(Stand s, Stand b)
    {
        await using var db = s.Builder.CreateContext();
        var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == s.Document.DocumentId).ConfigureAwait(false);
        document.IncludeSheet(s.Document.SheetDefId);
        document.IncludeSheet(b.Document.SheetDefId);
        var state = new ApprovalState(s.Document.DocumentId, b.Document.SheetDefId, s.PeriodKey);
        state.Submit(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The recorded moments: of the publication or of the added row, and of the approval.</summary>
    private static async Task<(DateTime? Changed, DateTime? Approved)> MomentsAsync(Stand s, Stand b, Created? version)
    {
        await using var db = s.Builder.CreateContext();
        var approved = await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Document.DocumentId && a.SheetDefId == b.Document.SheetDefId)
            .Select(a => a.ApprovedAt).SingleAsync().ConfigureAwait(false);
        var changed = version is { VersionId: var id }
            ? await db.MethodologyVersions.AsNoTracking().Where(v => v.Id == id).Select(v => v.PublishedAt).SingleAsync().ConfigureAwait(false)
            : (await db.Database.SqlQuery<DateTime>(
                    $"SELECT MAX(ChangedAt) AS Value FROM aud.RowChange WHERE DocumentId = {s.Document.DocumentId} AND RowKey = N'ADDED'")
                .ToListAsync().ConfigureAwait(false)).Single();
        return (changed, approved);
    }
}
