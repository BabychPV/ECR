// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.ColumnResult.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-column-shows-result: the author of a template says which result a month column shows, instead of a guess by its code — through HTTP
/// and SQL Server.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>Codes of their own: one choice for the whole header group, and the publication connects the columns.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task Chosen_result_connects_the_month_columns_of_the_group()
    {
        var s = await ArrangeAsync(209908, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "CR", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        var (v2, table) = await YearDraftAsync(s, builder).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "JAN_X", month: 1).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "FEB_X", month: 2).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "MAR_Y", month: 3).ConfigureAwait(true);
        await GroupAsync(s, table, ["JAN_X", "FEB_X"]).ConfigureAwait(true);

        await ChooseAsync(builder, v2, table, "JAN_X", "OUT_B", wholeGroup: true).ConfigureAwait(true);

        var results = await TableResultsAsync(builder, v2, table).ConfigureAwait(true);
        Assert.Contains("OUT_B", results.GetProperty("available").EnumerateArray().Select(a => a.GetProperty("result").GetString()));
        Assert.Equal(
            [("JAN_X", "OUT_B", true), ("FEB_X", "OUT_B", true), ("MAR_Y", null, false)],
            ShownOf(results).Where(c => c.Column != "OUT_A"));

        await PublishTemplateAsync(app, builder, v2).ConfigureAwait(true);
        Assert.Equal(
            [("FEB_X", "OUT_B"), ("JAN_X", "OUT_B"), ("OUT_A", "OUT_A")],
            (await BindingsOfVersionAsync(s, v2).ConfigureAwait(true)).Select(b => (b.Column, b.Output)));
    }

    /// <summary>A name no methodology has yet: saved, the column stays empty; the methodology that brings the result connects it.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task A_name_without_a_methodology_waits_for_its_publication()
    {
        var s = await ArrangeAsync(209909, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "CW", ["OUT_A"]).ConfigureAwait(true);
        var (v2, table) = await YearDraftAsync(s, builder).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "JAN_X", month: 1).ConfigureAwait(true);

        await ChooseAsync(builder, v2, table, "JAN_X", "LATER_1", wholeGroup: false).ConfigureAwait(true);
        await PublishTemplateAsync(app, builder, v2).ConfigureAwait(true);
        Assert.Equal(["OUT_A"], (await BindingsOfVersionAsync(s, v2).ConfigureAwait(true)).Select(b => b.Column));

        await PublishedAsync(u, s, "CL", ["LATER_1"]).ConfigureAwait(true);
        Assert.Equal(["JAN_X", "OUT_A"], (await BindingsOfVersionAsync(s, v2).ConfigureAwait(true)).Select(b => b.Column));
    }

    /// <summary>
    /// The first choice of a name must not take it from the columns that show it by their codes; the same month twice and a column without a
    /// month are refused; an empty name gives the column back to its code; a published version is not changed.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-column-shows-result")]
    public async Task Other_columns_keep_what_they_show_and_a_month_is_shown_once()
    {
        var s = await ArrangeAsync(209910, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "CK", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        var (v2, table) = await YearDraftAsync(s, builder).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "OUT_B_M01", month: 1).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "FEB_X", month: 2).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "JAN_Z", month: 1).ConfigureAwait(true);
        await AddCalculatedAsync(s, v2, "TOTAL").ConfigureAwait(true);

        await ChooseAsync(builder, v2, table, "FEB_X", "OUT_B", wholeGroup: false).ConfigureAwait(true);
        (string, string?, bool)[] chosen = [("OUT_B_M01", "OUT_B", true), ("FEB_X", "OUT_B", true), ("JAN_Z", null, false)];
        Assert.Equal(chosen, ShownOf(await TableResultsAsync(builder, v2, table).ConfigureAwait(true)).Where(c => c.Column != "OUT_A"));

        await RefusedAsync(builder, v2, table, "JAN_Z", "OUT_B", "err.ECR-TMPL-0422.resultMonthTaken").ConfigureAwait(true);
        await RefusedAsync(builder, v2, table, "JAN_Z", "TOTAL", "err.ECR-TMPL-0422.resultIsColumnCode").ConfigureAwait(true);
        await RefusedAsync(builder, v2, table, "TOTAL", "OUT_B", "err.ECR-TMPL-0422.resultNeedsMonthColumn").ConfigureAwait(true);
        Assert.Equal(chosen, ShownOf(await TableResultsAsync(builder, v2, table).ConfigureAwait(true)).Where(c => c.Column != "OUT_A"));

        await ChooseAsync(builder, v2, table, "FEB_X", null, wholeGroup: false).ConfigureAwait(true);
        Assert.Contains(("FEB_X", null, false), ShownOf(await TableResultsAsync(builder, v2, table).ConfigureAwait(true)));

        await PublishTemplateAsync(app, builder, v2).ConfigureAwait(true);
        await RefusedAsync(builder, v2, table, "FEB_X", "OUT_B", "err.ECR-TMPL-0409.structurallyFrozen").ConfigureAwait(true);
    }

    /// <summary>A copy of the stand's version with its months in columns.</summary>
    private static async Task<(int VersionId, int TableId)> YearDraftAsync(Stand s, HttpClient builder)
    {
        var versionId = await CloneTemplateAsync(builder, s.Document.TemplateVersionId, "2.0.0.0").ConfigureAwait(false);
        await UseMonthsInColumnsAsync(s, versionId, "OUT_A").ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        var sheets = db.SheetDefs.Where(x => x.TemplateVersionId == versionId).Select(x => x.Id);
        return (versionId, await db.TableDefs.Where(t => sheets.Contains(t.SheetDefId) && t.Code == s.TableCode).Select(t => t.Id)
            .SingleAsync().ConfigureAwait(false));
    }

    private static async Task GroupAsync(Stand s, int tableId, string[] columns)
    {
        await using var db = s.Builder.CreateContext();
        var group = new ColumnHeaderGroupDef(tableId, EcrCode.Create("GX"), Name("Group"), 1);
        db.ColumnHeaderGroupDefs.Add(group);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var column in await db.ColumnDefs.Where(c => c.TableDefId == tableId && columns.Contains(c.Code)).ToListAsync().ConfigureAwait(false))
        {
            column.SetHeaderGroup(group.Id);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static Task<HttpResponseMessage> PutResultAsync(
        HttpClient client, int versionId, int tableId, string column, string? result, bool wholeGroup)
        => client.PutAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/tables/{tableId}/columns/{column}/result", UriKind.Relative),
            new { result, wholeGroup });

    private static async Task ChooseAsync(HttpClient client, int versionId, int tableId, string column, string? result, bool wholeGroup)
    {
        using var response = await PutResultAsync(client, versionId, tableId, column, result, wholeGroup).ConfigureAwait(false);
        Assert.True(
            response.StatusCode == HttpStatusCode.NoContent,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}");
    }

    private static async Task RefusedAsync(HttpClient client, int versionId, int tableId, string column, string result, string messageKey)
    {
        using var response = await PutResultAsync(client, versionId, tableId, column, result, wholeGroup: false).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.False(response.IsSuccessStatusCode, body);
        Assert.Contains(messageKey, body, StringComparison.Ordinal);
    }

    private static async Task<JsonElement> TableResultsAsync(HttpClient client, int versionId, int tableId)
        => await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/template-versions/{versionId}/tables/{tableId}/results", UriKind.Relative)).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);

    private static List<(string Column, string? Result, bool IsChosen)> ShownOf(JsonElement results)
        => [.. results.GetProperty("columns").EnumerateArray().Select(c => (
            c.GetProperty("columnCode").GetString()!, c.GetProperty("result").GetString(), c.GetProperty("isChosen").GetBoolean()))];
}
