using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The methodology of an approved sheet sums the entries of a registry. An entry is added or deleted after the approval: the approved result
/// stays and the month is marked, as it is when a value of an entry is changed.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    [Theory(Skip = "TEMP")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-registry-or-version-changed")]
    public async Task An_approved_result_whose_registry_entry_was_added_or_deleted_stays_and_the_month_is_marked(bool added)
    {
        var s = await ArrangeAsync(added ? 209911 : 209912, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);
        var (registry, _) = await AddFactorAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        using var keeper = await SignInAsync(app, ["Registry.View", "Registry.EditData"], s, grant: null).ConfigureAwait(true);
        var second = new { clientRowId = "n", op = "upsert", code = "C2", values = new Dictionary<string, object?> { ["FACTOR"] = "1" } };
        var entryId = added ? 0L : (await BatchAsync(keeper, registry, second).ConfigureAwait(true)).GetProperty("entryId").GetInt64();

        // Value 4, factors 2 and 1: 12 with both entries, 8 with the first one alone.
        var (approved, today) = added ? (8m, 12m) : (12m, 8m);
        var m = await CreateScriptVersionAsync(u.Author, added ? "GA" : "GD").ConfigureAwait(true);
        await SaveTextAsync(
                u.Author, m,
                $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * REGSUM(\"{registry}\", ROW.FACTOR > 0, ROW.FACTOR);")
            .ConfigureAwait(true);
        await AddGoldenAsync(
                u.Author, m, b, rowIndex: 0, value: 4m, extra: [],
                expected: string.Create(CultureInfo.InvariantCulture, $$"""{"OUT_B":{{approved}}}"""))
            .ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(approved, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        // The other sheet stays a draft, so the month is still calculated.
        await ApproveSecondSheetAsync(s, b).ConfigureAwait(true);
        var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);
        Assert.Empty(await StaleMonthsAsync(admin, s).ConfigureAwait(true));

        await BatchAsync(keeper, registry, added ? second : new { clientRowId = "d", op = "delete", id = entryId }).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        // The answer of the calculation status is kept for a few seconds.
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
        var before = await StaleMonthsAsync(admin, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
        var after = await StaleMonthsAsync(admin, s).ConfigureAwait(true);
        Assert.Equal(approved, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        // What the number would be: the same month returned to draft and calculated.
        using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen"], s, GrantLevel.Approve).ConfigureAwait(true);
        using var returned = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction" }).ConfigureAwait(true);
        Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync().ConfigureAwait(true));
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(today, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        bool Marked(List<string> stale) => stale.Exists(month => month.StartsWith($"{s.PeriodKey}:", StringComparison.Ordinal));
        Assert.True(
            Marked(before) && Marked(after),
            $"An entry of the registry was {(added ? "added" : "deleted")} after the approval. The approved month shows {approved:0}, today it would "
            + $"be {today:0}. Marked months before the next recalculation: [{string.Join(", ", before)}], after it: [{string.Join(", ", after)}]. {app.ErrorsText}");
    }

    /// <summary>Applies one change of a registry the way its editor does and returns the answer for the row.</summary>
    private static async Task<JsonElement> BatchAsync(HttpClient client, string code, object item)
    {
        var body = await JsonAsync(
            await client.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{code}/entries/batch?dryRun=false", UriKind.Relative), new { items = new[] { item } }).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        Assert.True(body.GetProperty("applied").GetBoolean(), body.ToString());
        return body.GetProperty("rows")[0].Clone();
    }
}
