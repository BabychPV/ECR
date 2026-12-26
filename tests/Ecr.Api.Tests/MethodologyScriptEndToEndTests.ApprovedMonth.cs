using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-binding-change-marks-months: a publication does not alter an approved month. The binding it adds is switched off and named in the
/// answer; when the sheet is back in work, the binding is switched on by hand and the next version is published.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task CalculationBinding_added_by_a_publication_leaves_the_approved_month_alone_and_the_named_way_out_works()
    {
        var s = await ArrangeAsync(209908, ["OUT_A"], [("gas", 10m), ("oil", 7m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        using var editor = await SignInAsync(app, ["Calculation.View", "Calculation.EditRule"], s, grant: null).ConfigureAwait(true);

        // The month holds results of the output; the column is not bound (the state after a column was added to the template).
        var m = await CreateScriptVersionAsync(u.Author, "AP").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, s, 0, 10m, [], """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        await db.CalculationBindings.Where(b => b.MethodologyId == m.MethodologyId).ExecuteDeleteAsync().ConfigureAwait(true);
        var state = new ApprovalState(s.Document.DocumentId, s.Document.SheetDefId, s.PeriodKey);
        state.Submit(1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(true);
        Assert.Null(await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));

        // The second version is published; its binding is off, the person is told, the approved month shows what it showed.
        var second = await NextVersionAsync(u.Author, m, "2.0").ConfigureAwait(true);
        var published = await PublishVersionRawAsync(u.Publisher, second, "2099-02-01").ConfigureAwait(true);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        Assert.False(await BindingIsActiveAsync(s, m).ConfigureAwait(true));
        var warning = JsonDocument.Parse(published.Body).RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).Single(w => w.Contains("OUT_A", StringComparison.Ordinal));
        Assert.Contains($"{s.Document.DocumentId}, 2099-08", warning, StringComparison.Ordinal);
        Assert.Null(await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));

        // Until the output is bound the next version is refused, and switching the binding on is refused while the month is approved.
        var third = await NextVersionAsync(u.Author, second, "3.0").ConfigureAwait(true);
        var unbound = await PublishVersionRawAsync(u.Publisher, third, "2099-03-01").ConfigureAwait(true);
        Assert.True(unbound.Status == HttpStatusCode.UnprocessableEntity && unbound.Body.Contains("noBoundOutput", StringComparison.Ordinal), unbound.Body);
        Assert.Contains("bindingChangesApproved", (await SwitchOnAsync(editor, s, m).ConfigureAwait(true)).Body, StringComparison.Ordinal);

        // The way out named in the warning: the sheet back to work, the binding on, the next version published.
        state.Reopen(1, "back to work", DateTime.UtcNow);
        await db.SaveChangesAsync().ConfigureAwait(true);
        var switchedOn = await SwitchOnAsync(editor, s, m).ConfigureAwait(true);
        Assert.True(switchedOn.Status == HttpStatusCode.OK, switchedOn.Body);
        var last = await PublishVersionRawAsync(u.Publisher, third, "2099-03-01").ConfigureAwait(true);
        Assert.True(last.Status == HttpStatusCode.OK, last.Body);
        Assert.True(await BindingIsActiveAsync(s, m).ConfigureAwait(true));
        Assert.Equal(20m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));
    }

    private static async Task<bool> BindingIsActiveAsync(Stand s, Created m)
    {
        await using var db = s.Builder.CreateContext();
        return await db.CalculationBindings.AsNoTracking().Where(b => b.MethodologyId == m.MethodologyId).Select(b => b.IsActive)
            .SingleAsync().ConfigureAwait(false);
    }

    private static async Task<Created> NextVersionAsync(HttpClient client, Created previous, string number)
    {
        var version = await JsonAsync(
            await client.PostAsJsonAsync(
                new Uri($"/api/v1/methodologies/{previous.MethodologyId}/versions", UriKind.Relative),
                new { versionNumber = number, copyFromVersionId = previous.VersionId, level = "Configuration", engine = "Script" }).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        return previous with { VersionId = version.GetProperty("id").GetInt32() };
    }

    private static async Task<(HttpStatusCode Status, string Body)> PublishVersionRawAsync(HttpClient client, Created m, string effectiveFrom)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri(Root(m) + "/publish", UriKind.Relative), new { changeReason = "approved month", effectiveFrom }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static async Task<(HttpStatusCode Status, string Body)> SwitchOnAsync(HttpClient client, Stand s, Created m)
    {
        using var response = await client.PutAsJsonAsync(
            new Uri($"/api/v1/methodologies/{m.MethodologyId}/bindings/{s.Calculated[0].Id}/OUT_A", UriKind.Relative),
            new { matchJson = "{}", isActive = true }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }
}
