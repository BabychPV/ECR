using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F399: a source that starts from a permit, a registry or the gas composition is saved, exported and read from a file whole.</summary>
public sealed partial class ReportDatasetsApiTests
{
    private static string BasedFile(string code, string answers, string more = "")
        => $$"""
        {
          "schema": 1, "code": "{{code}}", "name": { "en": "Permits" }, "columns": [{ "code": "Note", "kind": "text" }],
          "sources": [{
            "templateCode": "", "sheetCode": "", "tableCode": "", "shape": "permitTable", {{more}}
            "base": { "permitType": "TYPE_A", "table": "LIMITS"{{answers}} },
            "map": { "Note": { "kind": "column", "column": "Number" } }
          }]
        }
        """;

    private static async Task<HttpResponseMessage> PostFileAsync(HttpClient client, Uri at, string json)
    {
        using var body = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.PostAsync(at, body).ConfigureAwait(false);
    }

    private static async Task<string> RefusedAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {text}");
        return text;
    }

    [Fact]
    public async Task A_source_of_a_new_base_is_kept_whole_and_one_of_an_unknown_type_is_not_published()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);
        var code = $"Base{Guid.NewGuid():N}"[..14];
        const string Answers = """, "drafts": "leaveOut", "notInForce": "leaveOut", "inForce": "range", "inForceFrom": "2026-01-01", "inForceTo": "2026-06-15" """;

        var created = await JsonAsync(await PostFileAsync(client, Root, BasedFile(code, Answers)).ConfigureAwait(true)).ConfigureAwait(true);
        var id = created.GetProperty("datasetId").GetInt32();
        var first = Encoding.UTF8.GetString(await client.GetByteArrayAsync(At(id, "export")).ConfigureAwait(true));
        using (var file = JsonDocument.Parse(first))
        {
            var source = file.RootElement.GetProperty("sources")[0];
            Assert.Equal("permitTable", source.GetProperty("shape").GetString());
            var start = source.GetProperty("base");
            Assert.Equal("LIMITS", start.GetProperty("table").GetString());
            Assert.Equal("range", start.GetProperty("inForce").GetString());
            Assert.Equal("2026-06-15", start.GetProperty("inForceTo").GetString());
        }

        var copy = await JsonAsync(await PostFileAsync(client, Root, first.Replace(code, code + "C", StringComparison.Ordinal)).ConfigureAwait(true)).ConfigureAwait(true);
        var second = Encoding.UTF8.GetString(await client.GetByteArrayAsync(At(copy.GetProperty("datasetId").GetInt32(), "export")).ConfigureAwait(true));
        Assert.Equal(first, second.Replace(code + "C", code, StringComparison.Ordinal));

        // The card gets the answers of the author back.
        var card = await JsonAsync(await client.GetAsync(At(id, "draft")).ConfigureAwait(true)).ConfigureAwait(true);
        var answers = card.GetProperty("spec").GetProperty("sources")[0].GetProperty("base");
        Assert.All(["drafts", "notInForce", "inForce", "inForceFrom", "inForceTo"], (string name) => Assert.NotEqual(JsonValueKind.Null, answers.GetProperty(name).ValueKind));

        // There is no such permit type: the publication says so and leaves the draft.
        var publish = await client.PostAsJsonAsync(
            At(id, "draft/publish"), new { rowVersion = created.GetProperty("rowVersion").GetString(), reason = "first" }).ConfigureAwait(true);
        Assert.Contains("rds.check.permitTypeMissing", await RefusedAsync(publish).ConfigureAwait(true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_draft_may_wait_for_its_answers_but_not_carry_months_it_does_not_have()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);
        var code = $"Base{Guid.NewGuid():N}"[..14];

        await JsonAsync(await PostFileAsync(client, Root, BasedFile(code, string.Empty)).ConfigureAwait(true)).ConfigureAwait(true);

        var refused = await PostFileAsync(client, Root, BasedFile(code + "M", string.Empty, "\"fromYearMonth\": 202601,")).ConfigureAwait(true);
        Assert.Contains("rds.check.baseMonthBounds", await RefusedAsync(refused).ConfigureAwait(true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Spaces_around_the_codes_of_a_base_are_not_kept()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Author).ConfigureAwait(true);
        var code = $"Base{Guid.NewGuid():N}"[..14];
        var file = BasedFile(code, string.Empty)
            .Replace("\"TYPE_A\"", "\" TYPE_A \"", StringComparison.Ordinal).Replace("\"LIMITS\"", "\"LIMITS \"", StringComparison.Ordinal);

        var created = await JsonAsync(await PostFileAsync(client, Root, file).ConfigureAwait(true)).ConfigureAwait(true);

        using var kept = JsonDocument.Parse(
            await client.GetByteArrayAsync(At(created.GetProperty("datasetId").GetInt32(), "export")).ConfigureAwait(true));
        var start = kept.RootElement.GetProperty("sources")[0].GetProperty("base");
        Assert.Equal("TYPE_A", start.GetProperty("permitType").GetString());
        Assert.Equal("LIMITS", start.GetProperty("table").GetString());
    }
}
