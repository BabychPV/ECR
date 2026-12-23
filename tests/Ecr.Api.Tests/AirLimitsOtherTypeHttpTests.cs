// tests/Ecr.Api.Tests/AirLimitsOtherTypeHttpTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-permit-field-roles: the emission import, the card and «where used» work for ANY permit type whose tables have the roles.
/// The second type is a copy of <c>AIR</c> with codes the application has never seen.
/// </summary>
/// <remarks>Mutation proof: look a table or a column up by its usual code again - the second type is refused or its card is empty.</remarks>
public sealed partial class AirLimitsImportHttpTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Another_type_with_other_codes_imports_the_same_file_to_the_same_card()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var small = Small(Synthetic.Bytes, 40);

        var usual = await NewPermitAsync(client, app);
        var resolutions = await ResolveAsync(app, client, usual, region, "OFFSHORE", small);
        _ = await ApplyBytesAsync(app, client, usual, small, new { region, area = "OFFSHORE", resolutions });
        var expected = await CardAsync(app, client, usual);
        Assert.NotEmpty(expected.GetProperty("sources").EnumerateArray());

        var type = await CopyOfAirAsync(app, client);
        var created = await ReadAsync(app, await client.PostAsJsonAsync(
            new Uri("/api/v1/permits", UriKind.Relative),
            new { typeCode = type, number = $"OT-{type}", validFrom = "2026-01-01", validTo = "2031-01-01" }));
        var other = created.GetProperty("id").GetInt64();

        // The nodes exist now, so nothing is to be created; the scope columns are read from this type.
        var fields = await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/air-limits/scope-fields?typeCode={type}", UriKind.Relative)));
        Assert.Equal((type, "Registry"), (fields.GetProperty("typeCode").GetString(), fields.GetProperty("region").GetProperty("kind").GetString()));
        _ = await ReadAsync(app, await PostFileAsync(client, "/api/v1/air-limits/import/analyse", small, new { typeCode = type }));
        _ = await ApplyBytesAsync(app, client, other, small, new { region, area = "OFFSHORE" });

        var actual = await CardAsync(app, client, other);
        Assert.Equal(type, actual.GetProperty("typeCode").GetString());
        Assert.Equal(Comparable(expected), Comparable(actual));

        // Where used: both permits, each under its own type.
        var node = actual.GetProperty("sources")[0].GetProperty("naeEntryId").GetInt64();
        using var scope = app.Services.CreateScope();
        var readers = scope.ServiceProvider.GetServices<Ecr.Application.Ports.IRegistryEntryReferenceReader>();
        await using var db = new Ecr.Infrastructure.Persistence.EcrDbContext(Options());
        var nae = (await db.RegistryEntries.FindAsync(node))!.RegistryDefId;
        var used = new List<string>();
        foreach (var reader in readers)
        {
            used.AddRange((await reader.ListAsync(nae, node, CancellationToken.None)).Select(r => r.PermitTypeCode));
        }

        Assert.Contains("AIR", used);
        Assert.Contains(type, used);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Type_with_the_usual_codes_but_without_roles_is_not_an_emission_type()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var type = await CopyOfAirAsync(app, client, otherCodes: false, roles: false);

        using var refused = await PostFileAsync(client, "/api/v1/air-limits/import/analyse", Small(Synthetic.Bytes, 5), new { typeCode = type });
        await AssertErrorAsync(app, refused, HttpStatusCode.UnprocessableEntity, "err.ECR-IMP-0422.airNotAirPermit");
    }

    private static readonly string[] SourceProperties =
    [
        "naeCode", "region", "area", "siteLabel", "productionCode", "sourceName", "quantity", "hoursPerYear", "emissionPointName", "sourceType",
        "height", "diameter", "velocity", "volume", "temperature", "x1", "y1", "x2", "y2",
    ];

    private static readonly string[] SubstanceProperties = ["substanceCode", "gramsPerSecond", "mgPerNm3", "tonsPerYear"];

    /// <summary>Everything a person sees on the card, without identifiers.</summary>
    private static List<string> Comparable(JsonElement card)
        => [.. card.GetProperty("sources").EnumerateArray().Select(s => string.Join('|', SourceProperties.Select(p => s.GetProperty(p).ToString()))
            + " => " + string.Join(';', s.GetProperty("substances").EnumerateArray().Select(x => string.Join(
                '|', SubstanceProperties.Select(p => x.GetProperty(p).ToString())))))];

    private static async Task<string> CopyOfAirAsync(EcrApiFactory app, HttpClient client, bool otherCodes = true, bool roles = true)
    {
        var code = $"Q{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        string Own(string text) => otherCodes ? "Z" + text.Replace("_", string.Empty, StringComparison.Ordinal) : text;

        var air = JsonNode.Parse((await ReadAsync(app, await client.GetAsync(new Uri("/api/v1/permit-types/AIR", UriKind.Relative)))).GetRawText())!;
        var tables = new JsonArray();
        foreach (var source in air["tables"]!.AsArray().Where(t => t!["systemRole"] is not null))
        {
            var table = source!.DeepClone();
            table["code"] = Own((string)table["code"]!);
            if (!roles)
            {
                table["systemRole"] = null;
            }

            foreach (var column in table["columns"]!.AsArray())
            {
                column!["code"] = Own((string)column["code"]!);
                if (column["siblingTableCode"] is { } sibling)
                {
                    column["siblingTableCode"] = Own((string)sibling!);
                }

                if (!roles)
                {
                    column["systemRole"] = null;
                }
            }

            tables.Add(table);
        }

        Assert.Equal(2, tables.Count);
        var name = new Dictionary<string, string> { ["en"] = $"Stacks {code}" };
        var created = await ReadAsync(app, await client.PostAsJsonAsync(
            new Uri("/api/v1/permit-types", UriKind.Relative), new { code, nameL10n = name, category = "Air" }));
        var draft = await ReadAsync(app, await client.PutAsJsonAsync(
            new Uri($"/api/v1/permit-types/{code}", UriKind.Relative),
            new { rowVersion = created.GetProperty("rowVersion").GetString(), nameL10n = name, category = "Air", tables, rules = Array.Empty<object>() }));
        _ = await ReadAsync(app, await client.PostAsJsonAsync(
            new Uri($"/api/v1/permit-types/{code}/publish", UriKind.Relative),
            new { reason = "a type with codes of its own", rowVersion = draft.GetProperty("rowVersion").GetString() }));
        return code;
    }
}
