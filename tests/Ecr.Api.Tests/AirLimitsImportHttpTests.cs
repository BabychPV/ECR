// tests/Ecr.Api.Tests/AirLimitsImportHttpTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Adapters.Tests.Excel.RegistryImport;
using Ecr.Application.Ports;
using Ecr.Application.Permits.AirLimits;
using Ecr.Application.Registries.Nae;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// NAE plan N3 end to end (HTTP + SQL Server): provisioning of the "Air Limits Import" permit type, the wizard backend (analyse,
/// preview, apply) with the SYNTHETIC ERA table 3.3 workbook (373 sources / 2,624 substance rows / 55 substances / 27 groups),
/// preview == commit, all or nothing, the replace scope with confirmation of other permits, the access matrix and "where used".
/// </summary>
/// <remarks>
/// Mutation proofs (local, not committed): drop the <c>ConfirmedOtherOwners</c> check in <c>RegistryImportService.CommitAsync</c> →
/// the replace-scope test applies without confirmation and fails; set <c>AirLimitsImportHandler.Permission</c> to
/// <c>Registry.View</c> → the access matrix returns 200 for a reader; drop the delete loop in <c>AirLimitsImportTarget</c> →
/// the re-import test doubles the rows.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class AirLimitsImportHttpTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool prepared;
    private static long siteNodeId;

    private static readonly string[] Admin =
    [
        "Registry.View", "Registry.EditDefinition", "Registry.EditData", "Registry.Publish", "Permit.EditType", "Permit.PublishType",
    ];

    private static readonly string[] Importer = ["Registry.View", "Registry.EditData"];

    private static readonly SyntheticEraTable33.Workbook Synthetic = SyntheticEraTable33.Build();

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("", 403, 403, 403)]
    [InlineData("Registry.View", 403, 403, 200)]
    [InlineData("Registry.EditData", 200, 200, 403)]
    public async Task Access_matrix__import_needs_edit_data_and_the_card_needs_view(string permissions, int analyse, int preview, int card)
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, Admin);
        var permitId = await NewPermitAsync(admin, app);
        using var client = await SignedInAsync(app, permissions.Split(',', StringSplitOptions.RemoveEmptyEntries));

        var a = await PostFileAsync(client, "/api/v1/air-limits/import/analyse", Synthetic.Bytes, new { });
        Assert.Equal((HttpStatusCode)analyse, a.StatusCode);
        var p = await PostFileAsync(client, $"/api/v1/permits/{permitId}/air-limits/import/preview", Synthetic.Bytes, new { region = NewRegion() });
        Assert.Equal((HttpStatusCode)preview, p.StatusCode);
        var c = await client.GetAsync(new Uri($"/api/v1/permits/{permitId}/air-limits", UriKind.Relative));
        Assert.Equal((HttpStatusCode)card, c.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Provision__is_idempotent_and_ships_the_built_in_profile()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);

        var again = await ReadAsync(app, await client.PostAsync(new Uri("/api/v1/air-limits/provision", UriKind.Relative), null));
        Assert.Equal("AIR", again.GetProperty("typeCode").GetString());
        Assert.False(again.GetProperty("typeCreated").GetBoolean());
        Assert.True(again.GetProperty("published").GetBoolean());
        Assert.False(again.GetProperty("profileCreated").GetBoolean());

        var profiles = await ReadAsync(app, await client.GetAsync(new Uri("/api/v1/air-limits/import-profiles", UriKind.Relative)));
        Assert.Contains(profiles.EnumerateArray(), p => p.GetProperty("code").GetString() == "ERA_TABLE_33" && p.GetProperty("builtIn").GetBoolean());

        var profile = await ReadAsync(app, await client.GetAsync(new Uri("/api/v1/air-limits/import-profiles/ERA_TABLE_33", UriKind.Relative)));
        Assert.Equal("naeCode", profile.GetProperty("spec").GetProperty("parentKeyField").GetString());

        using var reader = await SignedInAsync(app, "Registry.View");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync(new Uri("/api/v1/air-limits/provision", UriKind.Relative), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync(
            new Uri("/api/v1/air-limits/import-profiles/X1", UriKind.Relative),
            new { nameL10n = new Dictionary<string, string> { ["en"] = "x" }, spec = profile.GetProperty("spec"), rowVersion = (string?)null })).StatusCode);
    }

    /// <summary>
    /// ✎ AIR-ON-AIR (human 02.11: «таблиця параметрів відноситься до пермиту … а не як окремий тип»): provisioning appends the
    /// sources tables to the EXISTING AIR type as a new version; the type's own «Emission limits» table stays; no AIR_LIMITS type.
    /// REGION / AREA are configured like any column: Registry LAND_REGION (required) / Registry AIR_AREA (optional).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Provision__appends_the_sources_tables_to_the_existing_AIR_type_and_keeps_its_own_table()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);

        var type = await ReadAsync(app, await client.GetAsync(new Uri("/api/v1/permit-types/AIR", UriKind.Relative)));
        Assert.Equal("Published", type.GetProperty("status").GetString());
        Assert.True(type.GetProperty("version").GetInt32() >= 2, type.ToString());
        var tables = type.GetProperty("tables").EnumerateArray().ToDictionary(t => t.GetProperty("code").GetString()!);
        Assert.Contains(EmissionLimitsTable, tables.Keys);
        Assert.Contains(AirLimitsSchema.SourcesTable, tables.Keys);
        Assert.Contains(AirLimitsSchema.SubstancesTable, tables.Keys);
        Assert.Equal("LIMIT_NOTE", Assert.Single(tables[EmissionLimitsTable].GetProperty("columns").EnumerateArray()).GetProperty("code").GetString());

        var columns = tables[AirLimitsSchema.SourcesTable].GetProperty("columns").EnumerateArray().ToDictionary(c => c.GetProperty("code").GetString()!);
        Assert.Equal(("Lookup", "LAND_REGION", true), (columns["REGION"].GetProperty("dataType").GetString(), columns["REGION"].GetProperty("listRegistryCode").GetString(), columns["REGION"].GetProperty("required").GetBoolean()));
        Assert.Equal(("Lookup", "AIR_AREA", false), (columns["AREA"].GetProperty("dataType").GetString(), columns["AREA"].GetProperty("listRegistryCode").GetString(), columns["AREA"].GetProperty("required").GetBoolean()));

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri($"/api/v1/permit-types/AIR_LIMITS", UriKind.Relative))).StatusCode);
    }

    /// <summary>
    /// ✎ AIR-ON-AIR: scope values come from the registries (human 02.11: «Region і Area береться з Registrates») and map to the NAE
    /// tree by name (Atyrau → ATYRAU, Offshore → OFFSHORE; Mangistau is not in this tree).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task ScopeFields__registry_values_mapped_to_the_NAE_tree()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Importer);

        var fields = await ReadAsync(app, await client.GetAsync(new Uri("/api/v1/air-limits/scope-fields", UriKind.Relative)));
        Assert.Equal("AIR", fields.GetProperty("typeCode").GetString());

        var region = fields.GetProperty("region");
        Assert.Equal(("Registry", "LAND_REGION", true, true), (region.GetProperty("kind").GetString(), region.GetProperty("registryCode").GetString(), region.GetProperty("required").GetBoolean(), region.GetProperty("registryFound").GetBoolean()));
        var regions = region.GetProperty("options").EnumerateArray().ToDictionary(o => o.GetProperty("code").GetString()!);
        Assert.Equal("ATYRAU", regions["REG_001"].GetProperty("naeRegion").GetString());
        Assert.Equal(JsonValueKind.Null, regions["REG_002"].GetProperty("naeRegion").ValueKind);
        Assert.Equal(JsonValueKind.Number, regions["REG_001"].GetProperty("entryId").ValueKind);

        var area = fields.GetProperty("area");
        Assert.Equal(("Registry", "AIR_AREA", false), (area.GetProperty("kind").GetString(), area.GetProperty("registryCode").GetString(), area.GetProperty("required").GetBoolean()));
        var areas = area.GetProperty("options").EnumerateArray().ToDictionary(o => o.GetProperty("code").GetString()!);
        Assert.Equal(["OFFSHORE", "ONSHORE"], areas.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("Offshore", areas["OFFSHORE"].GetProperty("name").GetString());
        Assert.Equal("OFFSHORE", areas["OFFSHORE"].GetProperty("naeArea").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await (await SignedInAsync(app, [])).GetAsync(new Uri("/api/v1/air-limits/scope-fields", UriKind.Relative))).StatusCode);
    }

    /// <summary>
    /// ✎ AIR-ON-AIR: the import takes the registry entry ids as form fields, stores them on every source row (id + code for SSRS),
    /// says «not in NAE tree» for a region the tree does not know yet, and refuses an entry of another registry.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Import__takes_registry_entry_ids_and_stores_them_on_the_rows()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var regionCode = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var small = Small(Synthetic.Bytes, 40);

        var fields = await ReadAsync(app, await client.GetAsync(new Uri("/api/v1/air-limits/scope-fields", UriKind.Relative)));
        var regionId = fields.GetProperty("region").GetProperty("options").EnumerateArray().Single(o => o.GetProperty("code").GetString() == regionCode).GetProperty("entryId").GetInt64();
        var offshoreId = fields.GetProperty("area").GetProperty("options").EnumerateArray().Single(o => o.GetProperty("code").GetString() == "OFFSHORE").GetProperty("entryId").GetInt64();
        var scope = new Dictionary<string, string>
        {
            ["regionEntryId"] = regionId.ToString(CultureInfo.InvariantCulture),
            ["areaEntryId"] = offshoreId.ToString(CultureInfo.InvariantCulture),
        };

        var first = await ReadAsync(app, await PostFileWithFormAsync(client, Preview(permitId), small, new { }, scope));
        Assert.False(first.GetProperty("scopeInNaeTree").GetBoolean());
        Assert.Equal(regionId, first.GetProperty("regionEntryId").GetInt64());
        Assert.Equal(offshoreId, first.GetProperty("areaEntryId").GetInt64());
        var resolutions = first.GetProperty("preview").GetProperty("missing").EnumerateArray()
            .Select(m => (object)new { kind = "nae", code = m.GetProperty("code").GetString(), action = "create", createUnder = siteNodeId.ToString(CultureInfo.InvariantCulture) })
            .ToArray();

        var applied = await ReadAsync(app, await PostFileWithFormAsync(client, Apply(permitId), small, new { resolutions }, scope));
        Assert.Equal(regionId, applied.GetProperty("regionEntryId").GetInt64());
        Assert.True(applied.GetProperty("sources").GetInt32() > 0);

        var card = await CardAsync(app, client, permitId);
        Assert.All(card.GetProperty("sources").EnumerateArray(), s =>
        {
            Assert.Equal(regionId, s.GetProperty("regionEntryId").GetInt64());
            Assert.Equal(regionCode, s.GetProperty("regionEntryCode").GetString());
            Assert.Equal(offshoreId, s.GetProperty("areaEntryId").GetInt64());
            Assert.Equal("OFFSHORE", s.GetProperty("areaEntryCode").GetString());
        });

        // The region is in the NAE tree now (its NAE were created there): the same scope maps to it.
        var again = await ReadAsync(app, await PostFileWithFormAsync(client, Preview(permitId), small, new { }, scope));
        Assert.True(again.GetProperty("scopeInNaeTree").GetBoolean(), again.ToString());
        Assert.Equal(regionCode, again.GetProperty("region").GetString());

        // An entry of ANOTHER registry is not an area: 422, nothing read further.
        await AssertErrorAsync(
            app,
            await PostFileWithFormAsync(client, Preview(permitId), small, new { }, new Dictionary<string, string>(scope) { ["areaEntryId"] = scope["regionEntryId"] }),
            HttpStatusCode.UnprocessableEntity,
            "err.ECR-IMP-0422.airScopeInvalid");
    }

    private static async Task<HttpResponseMessage> PostFileWithFormAsync(
        HttpClient client, string url, byte[] bytes, object request, IReadOnlyDictionary<string, string> form)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "table33.xlsx");
        content.Add(new StringContent(JsonSerializer.Serialize(request, Web)), "request");
        foreach (var (name, value) in form)
        {
            content.Add(new StringContent(value), name);
        }

        return await client.PostAsync(new Uri(url, UriKind.Relative), content);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Golden__synthetic_workbook_through_the_endpoints_gives_373_2624_55_27()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);

        // Step 1-3: layout, header block, mapped columns.
        var analysis = (await ReadAsync(app, await PostFileAsync(client, "/api/v1/air-limits/import/analyse", Synthetic.Bytes, new { })))
            .GetProperty("analysis");
        Assert.True(analysis.GetProperty("canContinue").GetBoolean());
        Assert.Equal(373, analysis.GetProperty("stats").GetProperty("parents").GetInt32());
        Assert.Equal(2624, analysis.GetProperty("stats").GetProperty("children").GetInt32());
        Assert.Equal(55, analysis.GetProperty("stats").GetProperty("distinctChildKeys").GetInt32());
        Assert.Equal(27, analysis.GetProperty("stats").GetProperty("groupRows").GetInt32());
        Assert.Contains(analysis.GetProperty("header").GetProperty("mapped").EnumerateArray(), m => m.GetProperty("field").GetString() == "tonsPerYear");

        // Step 4, first look: no NAE node exists in the new region, so every source is an error with its row and column.
        var first = (await ReadAsync(app, await PostFileAsync(client, Preview(permitId), Synthetic.Bytes, new { region, area = "OFFSHORE" }))).GetProperty("preview");
        Assert.False(first.GetProperty("canApply").GetBoolean());
        Assert.Equal(373, first.GetProperty("missing").GetArrayLength());
        var missing = first.GetProperty("issues").EnumerateArray().First(i => i.GetProperty("messageKey").GetString() == "err.ECR-IMP-0422.regReferenceMissing");
        Assert.Equal("naeCode", missing.GetProperty("field").GetString());
        Assert.True(missing.GetProperty("row").GetInt32() > 0);
        Assert.False(string.IsNullOrEmpty(missing.GetProperty("column").GetString()));

        // Resolve: create every missing NAE under the site node. Substances all exist (the registry holds the 55 codes).
        var resolutions = first.GetProperty("missing").EnumerateArray()
            .Select(m => new { kind = "nae", code = m.GetProperty("code").GetString(), action = "create", createUnder = siteNodeId.ToString(CultureInfo.InvariantCulture) })
            .ToArray();
        var options = new { region, area = "OFFSHORE", resolutions };

        var preview = (await ReadAsync(app, await PostFileAsync(client, Preview(permitId), Synthetic.Bytes, options))).GetProperty("preview");
        Assert.True(preview.GetProperty("canApply").GetBoolean(), preview.GetProperty("issues").ToString());
        Assert.Equal(373, preview.GetProperty("diff").GetProperty("newParents").GetInt32());
        Assert.False(preview.GetProperty("replace").GetProperty("confirmationRequired").GetBoolean());

        // The one deliberately empty t/year cell: a per-row WARNING with row and column, not an error, not silent.
        var warnings = preview.GetProperty("issues").EnumerateArray().Where(i => i.GetProperty("severity").GetString()!.Equals("warning", StringComparison.OrdinalIgnoreCase)).ToList();
        var empty = Assert.Single(warnings, w => w.GetProperty("messageKey").GetString() == "err.ECR-IMP-0422.regValueEmpty");
        Assert.Equal("tonsPerYear", empty.GetProperty("field").GetString());
        Assert.True(empty.GetProperty("row").GetInt32() > 0);

        // Preview == commit: the apply needs the previewed fingerprint and applies exactly that plan.
        var fingerprint = preview.GetProperty("fingerprint").GetString();
        var applied = await ReadAsync(app, await PostFileAsync(client, Apply(permitId), Synthetic.Bytes, new { region, area = "OFFSHORE", resolutions, expectedFingerprint = fingerprint }));
        Assert.Equal(fingerprint, applied.GetProperty("fingerprint").GetString());
        Assert.Equal(373, applied.GetProperty("sources").GetInt32());
        Assert.Equal(2624, applied.GetProperty("substances").GetInt32());
        Assert.Equal(373, applied.GetProperty("createdNae").GetInt32());

        // The permit card: every source with its substances, totals computed from the rows.
        var card = await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/permits/{permitId}/air-limits", UriKind.Relative)));
        var sources = card.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(373, sources.Count);
        Assert.Equal(2624, card.GetProperty("substanceRows").GetInt32());
        Assert.Equal(55, card.GetProperty("totals").GetArrayLength());
        Assert.Equal(2624, sources.Sum(s => s.GetProperty("substances").GetArrayLength()));

        var modelTons = Synthetic.Model.SelectMany(m => m.Substances).Sum(s => s.TonsPerYear ?? 0m);
        var cardTons = card.GetProperty("totals").EnumerateArray().Sum(t => Dec(t.GetProperty("tonsPerYear")));
        Assert.Equal(modelTons, cardTons);

        // Values survive: canonical Latin source type (T / P1), a value of 3.5e-12 is not rounded, the diffuse source has no diameter.
        var byNae = sources.ToDictionary(s => s.GetProperty("naeCode").GetString()!);
        Assert.All(Synthetic.Model, m =>
        {
            var s = byNae[m.Nae];
            Assert.Equal(m.Type, s.GetProperty("sourceType").GetString());
            Assert.Equal(m.Name, s.GetProperty("sourceName").GetString());
            Assert.Equal(m.Height, Dec(s.GetProperty("height")));
            Assert.Equal(m.Diameter is null, s.GetProperty("diameter").ValueKind == JsonValueKind.Null);
            Assert.Equal(m.Substances.Count, s.GetProperty("substances").GetArrayLength());
        });
        var tiny = Synthetic.Model.SelectMany(m => m.Substances.Select(s => (m.Nae, s))).First(x => x.s.GramsPerSecond == 3.5e-12m);
        Assert.Contains(
            byNae[tiny.Nae].GetProperty("substances").EnumerateArray(),
            s => s.GetProperty("substanceCode").GetString() == tiny.s.Code && Dec(s.GetProperty("gramsPerSecond")) == 3.5e-12m);

        // "Where used" now answers: the NAE node is used by this permit, with the number of its substance rows.
        var sample = sources[0];
        var refs = await ReadAsync(app, await client.GetAsync(new Uri(
            $"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries/{sample.GetProperty("naeEntryId").GetInt64()}/references", UriKind.Relative)));
        var use = Assert.Single(refs.GetProperty("items").EnumerateArray());
        Assert.Equal(permitId, use.GetProperty("permitId").GetInt64());
        Assert.Equal("AIR", use.GetProperty("permitTypeCode").GetString());
        Assert.Equal(sample.GetProperty("substances").GetArrayLength(), use.GetProperty("substanceCount").GetInt32());

        var substanceEntryId = sample.GetProperty("substances")[0].GetProperty("substanceEntryId").GetInt64();
        var substanceRefs = await ReadAsync(app, await client.GetAsync(new Uri(
            $"/api/v1/registries/{Substances}/entries/{substanceEntryId}/references", UriKind.Relative)));
        Assert.Contains(substanceRefs.GetProperty("items").EnumerateArray(), i => i.GetProperty("permitId").GetInt64() == permitId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Reimport__replaces_the_permits_own_rows_without_duplicates()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var resolutions = await ResolveAllAsync(app, client, permitId, region);

        await ApplyAsync(app, client, permitId, new { region, area = "OFFSHORE", resolutions });

        var preview = (await ReadAsync(app, await PostFileAsync(client, Preview(permitId), Synthetic.Bytes, new { region, area = "OFFSHORE" }))).GetProperty("preview");
        Assert.True(preview.GetProperty("canApply").GetBoolean());
        Assert.Equal(373, preview.GetProperty("replace").GetProperty("thisOwner").GetProperty("parents").GetInt32());
        Assert.Equal(373, preview.GetProperty("diff").GetProperty("unchangedParents").GetInt32());
        Assert.Equal(0, preview.GetProperty("diff").GetProperty("newParents").GetInt32());

        var again = await ApplyAsync(app, client, permitId, new { region, area = "OFFSHORE" });
        Assert.Equal(373, again.GetProperty("replacedOwn").GetInt32());

        var card = await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/permits/{permitId}/air-limits", UriKind.Relative)));
        Assert.Equal(373, card.GetProperty("sources").GetArrayLength());
        Assert.Equal(2624, card.GetProperty("substanceRows").GetInt32());
    }

    /// <remarks>
    /// P1 06.11 «Add as new column»: a column added to AIR_SOURCES / AIR_SOURCE_SUBSTANCES through the permit-type API is filled
    /// by a profile field with the SAME code, and a re-import of the same file is «unchanged» (the stored row carries the added
    /// column too). Mutations (run, red): <c>InsertAsync</c> back on the fixed <c>ParentColumns</c>/<c>ChildColumns</c> — nothing
    /// stored; <c>StoredAsync</c> back on them — the re-import shows 373 «changed».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task AddedColumns__a_profile_field_with_the_column_code_is_stored_and_a_reimport_is_unchanged()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var stamp = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var pointCopy = $"POINT_COPY_{stamp}";
        var ndvYear = $"NDV_YEAR_{stamp}";
        await AddColumnAsync(app, client, AirLimitsSchema.SourcesTable, pointCopy, "String");
        await AddColumnAsync(app, client, AirLimitsSchema.SubstancesTable, ndvYear, "Int");
        var specJson = AddedColumnsSpec(pointCopy, ndvYear);
        var bytes = WithWorkshops();

        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var resolutions = await ResolveAllAsync(app, client, permitId, region);
        await ApplyBytesAsync(app, client, permitId, bytes, new { region, area = "OFFSHORE", resolutions, spec = specJson });

        await using (var db = new EcrDbContext(Options()))
        {
            async Task<List<RegistryValue>> ValuesOf(string code)
            {
                var fieldId = await db.RegistryFieldDefs.Where(f => f.Code == code).Select(f => f.Id).SingleAsync();
                return await db.RegistryValues.Where(v => v.RegistryFieldDefId == fieldId).ToListAsync();
            }

            var points = await ValuesOf(pointCopy);
            Assert.Equal(373, points.Count(v => v.ValueString?.StartsWith("WS-", StringComparison.Ordinal) == true));
            var years = await ValuesOf(ndvYear);
            Assert.True(years.Count(v => v.ValueNumeric is > 2000m) > 2000, $"stored years: {years.Count}");
        }

        var preview = (await ReadAsync(app, await PostFileAsync(
            client, Preview(permitId), bytes, new { region, area = "OFFSHORE", spec = specJson }))).GetProperty("preview");
        Assert.Equal(373, preview.GetProperty("diff").GetProperty("unchangedParents").GetInt32());
        Assert.Equal(0, preview.GetProperty("diff").GetProperty("changedParents").GetInt32());
    }

    /// <remarks>
    /// ✎ D-569 (P-1123-1, was F13-p198 P3-3 «keeps their values»): the last uploaded table is the only current one — a re-import
    /// with a profile that does NOT read the added columns leaves them EMPTY (no carry-over from the replaced rows), and the
    /// preview says so before the apply (<c>emptiedColumns</c>). Mutation (run locally, red): the carry branch back in
    /// <c>InsertAsync</c> — the values survive the second import.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task AddedColumns__a_reimport_whose_profile_does_not_read_them_empties_them_and_the_preview_says_so()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var stamp = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var pointCopy = $"POINT_KEEP_{stamp}";
        var ndvYear = $"NDV_KEEP_{stamp}";
        await AddColumnAsync(app, client, AirLimitsSchema.SourcesTable, pointCopy, "String");
        await AddColumnAsync(app, client, AirLimitsSchema.SubstancesTable, ndvYear, "Int");
        var bytes = WithWorkshops();

        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var resolutions = await ResolveAllAsync(app, client, permitId, region);
        await ApplyBytesAsync(app, client, permitId, bytes, new { region, area = "OFFSHORE", resolutions, spec = AddedColumnsSpec(pointCopy, ndvYear) });

        // The built-in profile (no added fields): the file still has B and AB, the profile just does not read them.
        var answer = await ReadAsync(app, await PostFileAsync(client, Preview(permitId), bytes, new { region, area = "OFFSHORE" }));
        var emptied = answer.GetProperty("emptiedColumns").EnumerateArray().Select(c => c.GetProperty("code").GetString()).ToList();
        Assert.Contains(pointCopy, emptied);
        Assert.Contains(ndvYear, emptied);
        Assert.Equal(373, answer.GetProperty("preview").GetProperty("diff").GetProperty("changedParents").GetInt32());
        await ApplyBytesAsync(app, client, permitId, bytes, new { region, area = "OFFSHORE" });

        await using var db = new EcrDbContext(Options());
        async Task<List<RegistryValue>> ValuesOf(string code)
        {
            var fieldId = await db.RegistryFieldDefs.Where(f => f.Code == code).Select(f => f.Id).SingleAsync();
            var live = db.RegistryEntries.Where(e => !e.IsDeleted).Select(e => e.Id);
            return await db.RegistryValues.Where(v => v.RegistryFieldDefId == fieldId && live.Contains(v.RegistryEntryId)).ToListAsync();
        }

        Assert.Empty(await ValuesOf(pointCopy));
        Assert.Empty(await ValuesOf(ndvYear));
    }

    /// <remarks>
    /// F13-p198 P3-1: «Add as new column» never publishes someone else's draft — the SERVER refuses, not only the client check:
    /// while another editor's draft of the AIR type is open, opening a new version is 409 ECR-PRM-4093, so the add-column flow
    /// (new-version → PUT → publish) stops before touching the draft; a PUT with a stale token is 409 too.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task TypeDraft__another_editors_open_draft_cannot_be_taken_over_by_add_column()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, Admin);
        using var importer = await SignedInAsync(app, Admin);
        var typeUrl = new Uri($"/api/v1/permit-types/{AirLimitsSchema.TypeCode}", UriKind.Relative);
        var newVersion = new Uri($"/api/v1/permit-types/{AirLimitsSchema.TypeCode}/new-version", UriKind.Relative);

        var published = await ReadAsync(app, await importer.GetAsync(typeUrl));
        if (published.GetProperty("hasUnpublishedChanges").GetBoolean())
        {
            // A draft left by another test: publish it so this test starts from a published type.
            await ReadAsync(app, await editor.PostAsJsonAsync(
                new Uri($"/api/v1/permit-types/{AirLimitsSchema.TypeCode}/publish", UriKind.Relative),
                new { reason = "F13-p198: close a leftover draft", rowVersion = published.GetProperty("rowVersion").GetString() }, Web));
            published = await ReadAsync(app, await importer.GetAsync(typeUrl));
        }

        var stale = published.GetProperty("rowVersion").GetString();
        var draft = await ReadAsync(app, await editor.PostAsync(newVersion, null)); // the other editor opens a draft

        // The importer read the type BEFORE the draft (the race): the server still refuses both steps.
        await AssertErrorAsync(app, await importer.PostAsync(newVersion, null), HttpStatusCode.Conflict, "ECR-PRM-4093");
        var takeOver = await importer.PutAsJsonAsync(typeUrl, new
        {
            rowVersion = stale,
            nameL10n = published.GetProperty("nameL10n"),
            category = published.GetProperty("category").GetString(),
            rules = published.GetProperty("rules"),
            tables = published.GetProperty("tables"),
        }, Web);
        Assert.Equal(HttpStatusCode.Conflict, takeOver.StatusCode);

        // The other editor's draft is untouched and theirs to publish.
        await ReadAsync(app, await editor.PostAsJsonAsync(
            new Uri($"/api/v1/permit-types/{AirLimitsSchema.TypeCode}/publish", UriKind.Relative),
            new { reason = "F13-p198: the editor publishes own draft", rowVersion = draft.GetProperty("rowVersion").GetString() }, Web));
    }

    /// <remarks>
    /// P1 07.11 «the user must SEE ALL imported data»: after an import with added columns the card (<c>GET …/air-limits</c>) lists
    /// the added columns of both tables with name and data type, carries their values on every source and substance row, and each
    /// row's <c>version</c> is what the generic batch write (<c>POST /registries/{code}/entries/batch</c>) checks: an edit of a
    /// built-in and an added value through it is visible in the card, and the old version is refused (<c>entryChanged</c>).
    /// Mutations (run, red): <c>AddedSourceColumns</c> returning nothing → no «sources» column and no source values; the row
    /// version left out of <c>AirRow</c> (<c>VersionOf</c> → <c>null</c>) → «version» is null and the edit cannot be checked.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Card__shows_added_columns_with_values_and_rows_edit_through_the_generic_batch_with_their_version()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var stamp = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var workshop = $"FILE_B_{stamp}";
        var year = $"FILE_AB_{stamp}";
        await AddColumnAsync(app, client, AirLimitsSchema.SourcesTable, workshop, "String");
        await AddColumnAsync(app, client, AirLimitsSchema.SubstancesTable, year, "Int");

        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var resolutions = await ResolveAllAsync(app, client, permitId, region);
        await ApplyBytesAsync(app, client, permitId, WithWorkshops(), new { region, area = "OFFSHORE", resolutions, spec = AddedColumnsSpec(workshop, year) });

        var card = await CardAsync(app, client, permitId);
        Assert.Equal(AirLimitsSchema.SourcesRegistry, card.GetProperty("sourcesRegistryCode").GetString());
        Assert.Equal(AirLimitsSchema.SubstancesRegistry, card.GetProperty("substancesRegistryCode").GetString());
        var columns = card.GetProperty("addedColumns").EnumerateArray().ToList();
        var workshopColumn = Assert.Single(columns, c => c.GetProperty("code").GetString() == workshop);
        Assert.Equal("sources", workshopColumn.GetProperty("table").GetString());
        Assert.Equal("String", workshopColumn.GetProperty("dataType").GetString());
        Assert.Equal(workshop, workshopColumn.GetProperty("nameL10n").GetProperty("en").GetString());
        var yearColumn = Assert.Single(columns, c => c.GetProperty("code").GetString() == year);
        Assert.Equal("substances", yearColumn.GetProperty("table").GetString());
        Assert.Equal("Int", yearColumn.GetProperty("dataType").GetString());
        Assert.DoesNotContain(columns, c => c.GetProperty("code").GetString() is AirLimitsSchema.Nae or AirLimitsSchema.SourceName or AirLimitsSchema.TonsPerYear or "PERMIT");

        var sources = card.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(373, sources.Count);
        Assert.All(sources, s => Assert.StartsWith("WS-", s.GetProperty("added").GetProperty(workshop).GetString(), StringComparison.Ordinal));
        var substances = sources.SelectMany(s => s.GetProperty("substances").EnumerateArray()).ToList();
        Assert.True(
            substances.Count(x => x.GetProperty("added").TryGetProperty(year, out var y) && Dec(y) > 2000m) > 2000,
            "substance rows with the added year");

        var source = sources.First(s => s.GetProperty("substances").GetArrayLength() > 0);
        var sourceVersion = source.GetProperty("version").GetString();
        Assert.False(string.IsNullOrEmpty(sourceVersion));
        var substance = source.GetProperty("substances")[0];
        var substanceVersion = substance.GetProperty("version").GetString();
        Assert.False(string.IsNullOrEmpty(substanceVersion));

        async Task<JsonElement> BatchAsync(string registry, long id, string? version, Dictionary<string, object?> values)
            => await ReadAsync(app, await client.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{registry}/entries/batch?dryRun=false", UriKind.Relative),
                new { items = new[] { new { clientRowId = "r1", op = "upsert", id, code = (string?)null, baseVersion = version, values } } },
                Web));

        var sourceId = source.GetProperty("id").GetInt64();
        var editedSource = await BatchAsync(AirLimitsSchema.SourcesRegistry, sourceId, sourceVersion, new() { [AirLimitsSchema.SourceName] = "Edited source", [workshop] = "WS-EDITED" });
        Assert.True(editedSource.GetProperty("applied").GetBoolean(), editedSource.GetRawText());
        var substanceId = substance.GetProperty("id").GetInt64();
        var editedSubstance = await BatchAsync(AirLimitsSchema.SubstancesRegistry, substanceId, substanceVersion, new() { [AirLimitsSchema.TonsPerYear] = 1.25m, [year] = 2031 });
        Assert.True(editedSubstance.GetProperty("applied").GetBoolean(), editedSubstance.GetRawText());

        var after = await CardAsync(app, client, permitId);
        var changed = after.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("id").GetInt64() == sourceId);
        Assert.Equal("Edited source", changed.GetProperty("sourceName").GetString());
        Assert.Equal("WS-EDITED", changed.GetProperty("added").GetProperty(workshop).GetString());
        Assert.NotEqual(sourceVersion, changed.GetProperty("version").GetString());
        var changedSubstance = changed.GetProperty("substances").EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == substanceId);
        Assert.Equal(1.25m, Dec(changedSubstance.GetProperty("tonsPerYear")));
        Assert.Equal(2031m, Dec(changedSubstance.GetProperty("added").GetProperty(year)));

        // The version the card showed BEFORE the edit is stale now: the generic write refuses it (the card reloads and shows why).
        var stale = await BatchAsync(AirLimitsSchema.SourcesRegistry, sourceId, sourceVersion, new() { [AirLimitsSchema.SourceName] = "Lost update" });
        Assert.False(stale.GetProperty("applied").GetBoolean());
        Assert.Contains("entryChanged", stale.GetRawText(), StringComparison.Ordinal);
    }

    /// <remarks>
    /// Pass 3 (UAT «Цех»): the human added the column «Цех» (code <c>FILE_B</c>) and then a profile field named «цех» with the
    /// header pattern «Цех» in the Advanced editor. The import stored a field only under a column CODE, so the values were parsed
    /// and silently dropped — the card showed «—». Now a field named after a column's display name (any case) is bound to that
    /// column, and a field that matches no column is reported by the analysis and the preview (<c>unsavedFields</c>).
    /// Red without the fix: <c>BindFields</c> returning the spec unchanged → the card's added value is absent.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task AddedColumns__a_field_named_after_the_column_display_name_reaches_the_card_and_an_unbound_field_is_reported()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var stamp = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var workshop = $"FILE_B_{stamp}";
        var title = $"Цех {stamp}";
        await AddColumnAsync(app, client, AirLimitsSchema.SourcesTable, workshop, "String", title);

        var era = Ecr.Application.RegistryImport.BuiltInImportProfiles.EraTable33;
        JsonElement Spec(params Ecr.Application.RegistryImport.ImportFieldSpec[] extra) => JsonDocument.Parse(new Ecr.Application.RegistryImport.RegistryImportSpec
        {
            Sheet = era.Sheet,
            Header = era.Header,
            DataStartRow = era.DataStartRow,
            GroupRows = era.GroupRows,
            ParentKeyField = era.ParentKeyField,
            ChildKeyField = era.ChildKeyField,
            NaMarkers = era.NaMarkers,
            Fields =
            [
                .. era.Fields,
                // The live profile's field: the display name in lower case, the header «Цех» by pattern (not by letter).
                new Ecr.Application.RegistryImport.ImportFieldSpec { Name = title.ToLowerInvariant(), Level = Ecr.Application.RegistryImport.ImportLevel.Parent, Patterns = ["Цех"] },
                .. extra,
            ],
        }.ToJson()).RootElement.Clone();
        var spec = Spec();

        var bytes = WithWorkshops();
        var analysis = await ReadAsync(app, await PostFileAsync(
            client,
            "/api/v1/air-limits/import/analyse",
            bytes,
            new { spec = Spec(new Ecr.Application.RegistryImport.ImportFieldSpec { Name = $"nowhere{stamp}", Level = Ecr.Application.RegistryImport.ImportLevel.Parent, Column = "C" }) }));
        Assert.Equal([$"nowhere{stamp}"], analysis.GetProperty("unsavedFields").EnumerateArray().Select(e => e.GetString()).ToList());

        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var resolutions = await ResolveAllAsync(app, client, permitId, region);
        await ApplyBytesAsync(app, client, permitId, bytes, new { region, area = "OFFSHORE", resolutions, spec });

        var card = await CardAsync(app, client, permitId);
        var sources = card.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(373, sources.Count);
        Assert.All(sources, s => Assert.StartsWith(
            "WS-",
            s.GetProperty("added").TryGetProperty(workshop, out var v) ? v.GetString() : null,
            StringComparison.Ordinal));
    }

    /// <remarks>
    /// Pass 3b (UAT P2-1): after «Add as new column» created «Цех» (<c>FILE_B</c>), a re-import of the same file with the built-in
    /// profile listed column B again under «Unmapped columns … Add as new column». Now a file column whose whole header equals an
    /// added column's display name is read into it: the analysis maps B to the column, the apply stores the values.
    /// Red without the fix: B is in <c>unmapped</c> and the card has no value for the column.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task AddedColumns__a_file_column_named_like_an_added_column_is_mapped_to_it_without_a_profile_field()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var stamp = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var workshop = $"FILE_B_{stamp}";
        var title = $"Цех {stamp}";
        await AddColumnAsync(app, client, AirLimitsSchema.SourcesTable, workshop, "String", title);
        var bytes = WithWorkshops(header: $" {title.ToLowerInvariant()} ");

        var analysis = await ReadAsync(app, await PostFileAsync(client, "/api/v1/air-limits/import/analyse", bytes, new { }));
        var header = analysis.GetProperty("analysis").GetProperty("header");
        Assert.True(
            header.GetProperty("mapped").EnumerateArray().Any(m => m.GetProperty("field").GetString() == workshop && m.GetProperty("columnLetter").GetString() == "B"),
            header.GetRawText());
        Assert.DoesNotContain(header.GetProperty("unmapped").EnumerateArray(), u => u.GetProperty("columnLetter").GetString() == "B");
        Assert.Empty(analysis.GetProperty("unsavedFields").EnumerateArray());

        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var resolutions = await ResolveAllAsync(app, client, permitId, region);
        await ApplyBytesAsync(app, client, permitId, bytes, new { region, area = "OFFSHORE", resolutions });

        var sources = (await CardAsync(app, client, permitId)).GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(373, sources.Count);
        Assert.All(sources, s => Assert.StartsWith(
            "WS-",
            s.GetProperty("added").TryGetProperty(workshop, out var v) ? v.GetString() : null,
            StringComparison.Ordinal));
    }

    /// <summary>ERA table 3.3 with two extra profile fields: column B → a source field, column AB (integer) → a substance field.</summary>
    private static JsonElement AddedColumnsSpec(string parentField, string childField)
    {
        var era = Ecr.Application.RegistryImport.BuiltInImportProfiles.EraTable33;
        var spec = new Ecr.Application.RegistryImport.RegistryImportSpec
        {
            Sheet = era.Sheet,
            Header = era.Header,
            DataStartRow = era.DataStartRow,
            GroupRows = era.GroupRows,
            ParentKeyField = era.ParentKeyField,
            ChildKeyField = era.ChildKeyField,
            NaMarkers = era.NaMarkers,
            Fields =
            [
                .. era.Fields,
                new Ecr.Application.RegistryImport.ImportFieldSpec { Name = parentField, Level = Ecr.Application.RegistryImport.ImportLevel.Parent, Column = "B" },
                new Ecr.Application.RegistryImport.ImportFieldSpec
                {
                    Name = childField, Level = Ecr.Application.RegistryImport.ImportLevel.Child, Column = "AB", Parser = Ecr.Application.RegistryImport.ImportParser.Integer,
                },
            ],
        };
        return JsonDocument.Parse(spec.ToJson()).RootElement.Clone();
    }

    /// <summary>The synthetic workbook with column B («Цех», empty in the form) filled on every source row (the NAE number sits in G).</summary>
    private static byte[] WithWorkshops(string? header = null)
    {
        using var input = new MemoryStream(Synthetic.Bytes);
        using var book = new ClosedXML.Excel.XLWorkbook(input);
        var sheet = book.Worksheets.First();
        if (header is not null)
        {
            sheet.Cell("B4").Value = header;
        }

        foreach (var row in sheet.RowsUsed().Where(r => r.RowNumber() > 7 && !r.Cell("G").IsEmpty()))
        {
            row.Cell("B").Value = "WS-" + row.Cell("G").GetFormattedString();
        }

        using var output = new MemoryStream();
        book.SaveAs(output);
        return output.ToArray();
    }

    /// <summary>Adds a column to a table of the AIR type the way the type editor does: new version → PUT → publish.</summary>
    private static async Task AddColumnAsync(EcrApiFactory app, HttpClient client, string table, string code, string dataType, string? name = null)
    {
        var type = await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/permit-types/{AirLimitsSchema.TypeCode}", UriKind.Relative)));
        if (!type.GetProperty("hasUnpublishedChanges").GetBoolean())
        {
            type = await ReadAsync(app, await client.PostAsync(new Uri($"/api/v1/permit-types/{AirLimitsSchema.TypeCode}/new-version", UriKind.Relative), null));
        }

        var tables = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(type.GetProperty("tables").GetRawText(), Web)!;
        var target = tables.Single(t => t["code"].GetString() == table);
        var columns = JsonSerializer.Deserialize<List<JsonElement>>(target["columns"].GetRawText(), Web)!;
        var order = columns.Max(c => c.GetProperty("order").GetInt32()) + 1;
        columns.Add(JsonSerializer.SerializeToElement(
            new
            {
                code, nameL10n = new Dictionary<string, string> { ["en"] = name ?? code }, dataType, order, required = false, key = false,
                choices = (string[]?)null, group = (string?)null, listRegistryCode = (string?)null, listScope = (string?)null,
                precision = (int?)null, scale = (int?)null, siblingTableCode = (string?)null, unitId = (int?)null,
            },
            Web));
        target["columns"] = JsonSerializer.SerializeToElement(columns, Web);

        var replaced = await ReadAsync(app, await client.PutAsJsonAsync(
            new Uri($"/api/v1/permit-types/{AirLimitsSchema.TypeCode}", UriKind.Relative),
            new
            {
                rowVersion = type.GetProperty("rowVersion").GetString(),
                nameL10n = type.GetProperty("nameL10n"),
                category = type.GetProperty("category").GetString(),
                rules = type.GetProperty("rules"),
                tables,
            },
            Web));
        await ReadAsync(app, await client.PostAsJsonAsync(
            new Uri($"/api/v1/permit-types/{AirLimitsSchema.TypeCode}/publish", UriKind.Relative),
            new { reason = "P1 06.11: added column test", rowVersion = replaced.GetProperty("rowVersion").GetString() },
            Web));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task ReplaceScope__other_permits_rows_for_the_same_nae_need_an_explicit_confirmation()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var first = await NewPermitAsync(client, app);
        var second = await NewPermitAsync(client, app);
        var resolutions = await ResolveAllAsync(app, client, first, region);
        await ApplyAsync(app, client, first, new { region, area = "OFFSHORE", resolutions });

        // The second permit imports the same NAE: the preview lists the first permit with its counts.
        var preview = (await ReadAsync(app, await PostFileAsync(client, Preview(second), Synthetic.Bytes, new { region, area = "OFFSHORE" }))).GetProperty("preview");
        Assert.True(preview.GetProperty("canApply").GetBoolean());
        var replace = preview.GetProperty("replace");
        Assert.True(replace.GetProperty("confirmationRequired").GetBoolean());
        var other = Assert.Single(replace.GetProperty("otherOwners").EnumerateArray());
        Assert.Equal(first.ToString(CultureInfo.InvariantCulture), other.GetProperty("ownerKey").GetString());
        Assert.Equal(373, other.GetProperty("parents").GetInt32());
        Assert.Equal(2624, other.GetProperty("children").GetInt32());
        Assert.False(string.IsNullOrEmpty(other.GetProperty("label").GetString()));
        // ✎ D-569: the preview lists the other permit's rows it takes (per NAE), labelled with that permit, not as this permit's removals.
        var theirRows = preview.GetProperty("rows").EnumerateArray()
            .Where(r => r.TryGetProperty("ownerLabel", out var o) && o.GetString() == other.GetProperty("label").GetString()).ToList();
        Assert.Equal(373, theirRows.Count(r => r.GetProperty("childKey").ValueKind == JsonValueKind.Null));
        Assert.All(theirRows, r => Assert.Equal("Removed", r.GetProperty("kind").GetString()));
        Assert.Equal(0, preview.GetProperty("diff").GetProperty("removedParents").GetInt32());

        // Without the confirmation nothing is written.
        var refused = await PostFileAsync(client, Apply(second), Synthetic.Bytes, new { region, area = "OFFSHORE", expectedFingerprint = preview.GetProperty("fingerprint").GetString() });
        await AssertErrorAsync(app, refused, HttpStatusCode.UnprocessableEntity, "err.ECR-IMP-0422.regReplaceNotConfirmed");
        Assert.Equal(373, (await CardAsync(app, client, first)).GetProperty("sources").GetArrayLength());
        Assert.Equal(0, (await CardAsync(app, client, second)).GetProperty("sources").GetArrayLength());

        // With it the first permit loses the rows and the second gets them.
        var done = await ApplyAsync(app, client, second, new
        {
            region,
            area = "OFFSHORE",
            confirmedOtherOwners = new[] { first.ToString(CultureInfo.InvariantCulture) },
            expectedFingerprint = preview.GetProperty("fingerprint").GetString(),
        });
        Assert.Equal(373, Assert.Single(done.GetProperty("replacedOthers").EnumerateArray()).GetProperty("parents").GetInt32());
        Assert.Equal(0, (await CardAsync(app, client, first)).GetProperty("sources").GetArrayLength());
        Assert.Equal(373, (await CardAsync(app, client, second)).GetProperty("sources").GetArrayLength());
    }

    /// <summary>
    /// P1 UAT 07.11: the wizard re-analyses with an unsaved specification that carries a field just added in the editor (a name,
    /// no column, no header text). The analysis answers 200 with the field reported as <c>regColumnMissing</c> next to its name and
    /// the rest of the file read (373 sources); only SAVING such a profile is refused (<c>422 regSpecInvalid</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Analyse__a_field_without_a_column_is_a_finding_not_a_refused_request_and_saving_it_is_refused()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);

        var builtIn = await ReadAsync(app, await client.GetAsync(new Uri("/api/v1/air-limits/import-profiles/ERA_TABLE_33", UriKind.Relative)));
        var spec = System.Text.Json.Nodes.JsonNode.Parse(builtIn.GetProperty("spec").GetRawText())!.AsObject();
        spec["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = "Цех",
            ["patterns"] = new System.Text.Json.Nodes.JsonArray(),
            ["level"] = "Child",
            ["parser"] = "Text",
        });

        var analysis = (await ReadAsync(app, await PostFileAsync(client, "/api/v1/air-limits/import/analyse", Synthetic.Bytes, new { spec })))
            .GetProperty("analysis");
        Assert.True(analysis.GetProperty("canContinue").GetBoolean(), analysis.ToString());
        Assert.Equal(373, analysis.GetProperty("stats").GetProperty("parents").GetInt32());
        var finding = Assert.Single(analysis.GetProperty("issues").EnumerateArray(), i => i.GetProperty("field").GetString() == "Цех");
        Assert.Equal("err.ECR-IMP-0422.regColumnMissing", finding.GetProperty("messageKey").GetString());
        Assert.Equal("warning", finding.GetProperty("severity").GetString(), StringComparer.OrdinalIgnoreCase);

        var code = $"NOCOL_{Guid.NewGuid():N}".ToUpperInvariant();
        var saved = await client.PutAsJsonAsync(
            new Uri($"/api/v1/air-limits/import-profiles/{code}", UriKind.Relative),
            new { nameL10n = new Dictionary<string, string> { ["en"] = "no column" }, spec, rowVersion = (string?)null });
        await AssertErrorAsync(app, saved, HttpStatusCode.UnprocessableEntity, "err.ECR-IMP-0422.regSpecInvalid");
    }

    /// <summary>
    /// Air pass2 (human pass 07.11, P2): «Save as profile…» sends no token. Under a code that is taken the answer is «a profile
    /// with this code already exists» (<c>profileCodeTaken</c>), not «changed after you opened it»; with the profile's current
    /// token the same request overwrites it. The built-in <c>ERA_TABLE_33</c> is never overwritten from the wizard, token or not
    /// (<c>profileBuiltIn</c>), and stays unchanged.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task SaveProfile__a_taken_code_is_code_taken_overwrite_needs_the_token_and_the_built_in_is_never_overwritten()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);

        var builtIn = await ReadAsync(app, await client.GetAsync(new Uri("/api/v1/air-limits/import-profiles/ERA_TABLE_33", UriKind.Relative)));
        var spec = builtIn.GetProperty("spec");
        var code = $"PASS2_{Guid.NewGuid():N}".ToUpperInvariant();
        var uri = new Uri($"/api/v1/air-limits/import-profiles/{code}", UriKind.Relative);

        var created = await ReadAsync(app, await client.PutAsJsonAsync(
            uri, new { nameL10n = new Dictionary<string, string> { ["en"] = "first" }, spec, rowVersion = (string?)null }));
        Assert.Equal(code, created.GetProperty("code").GetString());

        await AssertErrorAsync(
            app,
            await client.PutAsJsonAsync(uri, new { nameL10n = new Dictionary<string, string> { ["en"] = "second" }, spec, rowVersion = (string?)null }),
            HttpStatusCode.Conflict,
            "err.ECR-REG-0409.profileCodeTaken");

        var current = await ReadAsync(app, await client.GetAsync(uri));
        Assert.Equal("first", current.GetProperty("nameL10n").GetProperty("en").GetString());
        var overwritten = await ReadAsync(app, await client.PutAsJsonAsync(
            uri, new { nameL10n = new Dictionary<string, string> { ["en"] = "second" }, spec, rowVersion = current.GetProperty("rowVersion").GetString() }));
        Assert.Equal("second", overwritten.GetProperty("nameL10n").GetProperty("en").GetString());

        // A stale token is still «changed after you opened it».
        await AssertErrorAsync(
            app,
            await client.PutAsJsonAsync(uri, new { nameL10n = new Dictionary<string, string> { ["en"] = "third" }, spec, rowVersion = current.GetProperty("rowVersion").GetString() }),
            HttpStatusCode.Conflict,
            "err.ECR-REG-0409.profileChanged");

        var builtInUri = new Uri("/api/v1/air-limits/import-profiles/ERA_TABLE_33", UriKind.Relative);
        await AssertErrorAsync(
            app,
            await client.PutAsJsonAsync(builtInUri, new { nameL10n = new Dictionary<string, string> { ["en"] = "mine" }, spec, rowVersion = (string?)null }),
            HttpStatusCode.Conflict,
            "err.ECR-REG-0409.profileBuiltIn");
        await AssertErrorAsync(
            app,
            await client.PutAsJsonAsync(builtInUri, new { nameL10n = new Dictionary<string, string> { ["en"] = "mine" }, spec, rowVersion = builtIn.GetProperty("rowVersion").GetString() }),
            HttpStatusCode.Conflict,
            "err.ECR-REG-0409.profileBuiltIn");
        var after = await ReadAsync(app, await client.GetAsync(builtInUri));
        Assert.Equal(builtIn.GetProperty("rowVersion").GetString(), after.GetProperty("rowVersion").GetString());
    }

    /// <summary>
    /// Air pass 3 (UAT: «existing profiles cannot be edited, re-saved or deleted»): <c>DELETE …/import-profiles/{code}</c> needs
    /// <c>Registry.EditDefinition</c> and the token read with the profile — a stale or missing one is <c>profileChanged</c> and
    /// nothing is deleted; the built-in profile is <c>profileBuiltIn</c>; an unknown code is 404. After the delete the profile is
    /// gone from the list and the GET is 404. Red without the fix: no DELETE route (405).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task DeleteProfile__needs_the_current_token_never_takes_the_built_in_and_removes_the_profile()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, Admin);

        var spec = (await ReadAsync(app, await admin.GetAsync(new Uri("/api/v1/air-limits/import-profiles/ERA_TABLE_33", UriKind.Relative)))).GetProperty("spec");
        var code = $"PASS3_{Guid.NewGuid():N}".ToUpperInvariant();
        var uri = new Uri($"/api/v1/air-limits/import-profiles/{code}", UriKind.Relative);
        var created = await ReadAsync(app, await admin.PutAsJsonAsync(
            uri, new { nameL10n = new Dictionary<string, string> { ["en"] = "first" }, spec, rowVersion = (string?)null }));
        var firstToken = created.GetProperty("rowVersion").GetString()!;
        var resaved = await ReadAsync(app, await admin.PutAsJsonAsync(
            uri, new { nameL10n = new Dictionary<string, string> { ["en"] = "second" }, spec, rowVersion = firstToken }));
        var token = resaved.GetProperty("rowVersion").GetString()!;

        Uri Delete(string profile, string? rowVersion)
            => new($"/api/v1/air-limits/import-profiles/{profile}{(rowVersion is null ? string.Empty : "?rowVersion=" + Uri.EscapeDataString(rowVersion))}", UriKind.Relative);

        using (var importer = await SignedInAsync(app, Importer))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await importer.DeleteAsync(Delete(code, token))).StatusCode);
        }

        await AssertErrorAsync(app, await admin.DeleteAsync(Delete(code, null)), HttpStatusCode.Conflict, "err.ECR-REG-0409.profileChanged");
        await AssertErrorAsync(app, await admin.DeleteAsync(Delete(code, firstToken)), HttpStatusCode.Conflict, "err.ECR-REG-0409.profileChanged");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(uri)).StatusCode);

        var builtIn = await ReadAsync(app, await admin.GetAsync(new Uri("/api/v1/air-limits/import-profiles/ERA_TABLE_33", UriKind.Relative)));
        await AssertErrorAsync(
            app,
            await admin.DeleteAsync(Delete("ERA_TABLE_33", builtIn.GetProperty("rowVersion").GetString())),
            HttpStatusCode.Conflict,
            "err.ECR-REG-0409.profileBuiltIn");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync(Delete($"NOPE_{code}", token))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(Delete(code, token))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(uri)).StatusCode);
        var list = await ReadAsync(app, await admin.GetAsync(new Uri("/api/v1/air-limits/import-profiles", UriKind.Relative)));
        Assert.DoesNotContain(list.EnumerateArray(), p => p.GetProperty("code").GetString() == code);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(new Uri("/api/v1/air-limits/import-profiles/ERA_TABLE_33", UriKind.Relative))).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task AllOrNothing__an_unknown_or_empty_substance_blocks_the_whole_import_with_row_and_column()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var resolutions = await ResolveAllAsync(app, client, permitId, region);

        var analysis = (await ReadAsync(app, await PostFileAsync(client, "/api/v1/air-limits/import/analyse", Synthetic.Bytes, new { }))).GetProperty("analysis");
        var column = analysis.GetProperty("header").GetProperty("mapped").EnumerateArray()
            .Single(m => m.GetProperty("field").GetString() == "substanceCode").GetProperty("columnLetter").GetString()!;
        var row = Synthetic.FirstSourceRow;

        var unknown = Edit(Synthetic.Bytes, column, row, "9999");
        var p1 = (await ReadAsync(app, await PostFileAsync(client, Preview(permitId), unknown, new { region, area = "OFFSHORE", resolutions }))).GetProperty("preview");
        Assert.False(p1.GetProperty("canApply").GetBoolean());
        var e1 = p1.GetProperty("issues").EnumerateArray().Single(i => i.GetProperty("severity").GetString()!.Equals("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("err.ECR-IMP-0422.regReferenceMissing", e1.GetProperty("messageKey").GetString());
        Assert.Equal((row, column, "substanceCode"), (e1.GetProperty("row").GetInt32(), e1.GetProperty("column").GetString()!, e1.GetProperty("field").GetString()!));

        var blank = Edit(Synthetic.Bytes, column, row, null);
        var p2 = (await ReadAsync(app, await PostFileAsync(client, Preview(permitId), blank, new { region, area = "OFFSHORE", resolutions }))).GetProperty("preview");
        var e2 = p2.GetProperty("issues").EnumerateArray().First(i => i.GetProperty("severity").GetString()!.Equals("error", StringComparison.OrdinalIgnoreCase));
        Assert.Equal((row, column), (e2.GetProperty("row").GetInt32(), e2.GetProperty("column").GetString()!));

        // Apply refuses and writes nothing: no source, no substance, no NAE node of this region.
        var refused = await PostFileAsync(client, Apply(permitId), unknown, new { region, area = "OFFSHORE", resolutions });
        await AssertErrorAsync(app, refused, HttpStatusCode.UnprocessableEntity, "err.ECR-IMP-0422.regRejected");
        Assert.Equal(0, (await CardAsync(app, client, permitId)).GetProperty("sources").GetArrayLength());
        var tree = await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/tree", UriKind.Relative)));
        Assert.DoesNotContain(tree.GetProperty("nodes").EnumerateArray(), n => (n.GetProperty("code").GetString() ?? "").Contains($"_{region}_", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Request_errors__region_is_required_and_a_foreign_permit_is_refused()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var permitId = await NewPermitAsync(client, app);

        await AssertErrorAsync(app, await PostFileAsync(client, Preview(permitId), Synthetic.Bytes, new { }), HttpStatusCode.UnprocessableEntity, "err.ECR-IMP-0422.airScopeInvalid");

        // ✎ AIR-ON-AIR: a value outside the configured registry is refused (Registry kind: LAND_REGION / AIR_AREA).
        await AssertErrorAsync(
            app, await PostFileAsync(client, Preview(permitId), Synthetic.Bytes, new { region = "NOT_A_REGION_X1" }),
            HttpStatusCode.UnprocessableEntity, "err.ECR-IMP-0422.airScopeInvalid");
        await AssertErrorAsync(
            app, await PostFileAsync(client, Preview(permitId), Synthetic.Bytes, new { region = NewRegion(), area = "NOT_AN_AREA" }),
            HttpStatusCode.UnprocessableEntity, "err.ECR-IMP-0422.airScopeInvalid");

        await AssertErrorAsync(
            app, await PostFileAsync(client, Preview(permitId), Synthetic.Bytes, new { region = NewRegion(), profileCode = "NOPE" }),
            HttpStatusCode.UnprocessableEntity, "err.ECR-IMP-0422.airProfileUnknown");
        Assert.Equal(HttpStatusCode.NotFound, (await PostFileAsync(client, Preview(999_999_999), Synthetic.Bytes, new { region = NewRegion() })).StatusCode);
    }

    // ---------- N3b: the apply is set-based ----------

    /// <summary>
    /// Ceiling for the wall time of ONE apply of the full golden file (first import and replace). The real numbers are an order of
    /// magnitude lower (see the commit); the ceiling is CI-safe and still far below the per-entry deletes it replaced (3+ minutes).
    /// </summary>
    private static readonly TimeSpan ApplyCeiling = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Ceiling for SQL commands of ONE apply of the full file: the work is chunked (EF insert batches of ~42 rows for ~30k rows) and
    /// does not grow per deleted entry. The per-entry delete it replaced issued ~15 commands for each of the 2,997 rows.
    /// </summary>
    private const int ApplyCommandCeiling = 3000;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Apply__full_file_first_import_and_replace_stay_inside_the_time_and_query_budget()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var bystander = await NewPermitAsync(client, app);
        var resolutions = await ResolveAsync(app, client, permitId, region, "OFFSHORE", Synthetic.Bytes);

        // Another permit in ANOTHER region: its rows must come through both applies untouched.
        var otherRegion = NewRegion();
        var otherResolutions = await ResolveAsync(app, client, bystander, otherRegion, "OFFSHORE", Synthetic.Bytes);
        await ApplyBytesAsync(app, client, bystander, Synthetic.Bytes, new { region = otherRegion, area = "OFFSHORE", resolutions = otherResolutions });

        using var counter = new SqlClientCommandCounter();

        counter.Tally.Reset();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var first = await ApplyBytesAsync(app, client, permitId, Synthetic.Bytes, new { region, area = "OFFSHORE", resolutions });
        var firstTime = clock.Elapsed;
        var firstCommands = counter.Tally.Snapshot();
        Assert.Equal(373, first.GetProperty("sources").GetInt32());
        Assert.Equal(2624, first.GetProperty("substances").GetInt32());

        counter.Tally.Reset();
        clock.Restart();
        var again = await ApplyBytesAsync(app, client, permitId, Synthetic.Bytes, new { region, area = "OFFSHORE" });
        var replaceTime = clock.Elapsed;
        var replaceCommands = counter.Tally.Snapshot();
        Assert.Equal(373, again.GetProperty("replacedOwn").GetInt32());

        output.WriteLine($"first import: {firstTime.TotalSeconds:F1} s, {firstCommands.Total} commands");
        output.WriteLine($"replace:      {replaceTime.TotalSeconds:F1} s, {replaceCommands.Total} commands");
        output.WriteLine(replaceCommands.Format());

        Assert.True(firstTime <= ApplyCeiling, $"first import took {firstTime.TotalSeconds:F1} s (ceiling {ApplyCeiling.TotalSeconds} s)");
        Assert.True(replaceTime <= ApplyCeiling, $"replace took {replaceTime.TotalSeconds:F1} s (ceiling {ApplyCeiling.TotalSeconds} s)");
        Assert.True(firstCommands.Total <= ApplyCommandCeiling, $"first import issued {firstCommands.Total} commands\n{firstCommands.Format()}");
        Assert.True(replaceCommands.Total <= ApplyCommandCeiling, $"replace issued {replaceCommands.Total} commands\n{replaceCommands.Format()}");

        // Correctness after the replace: exactly one copy of everything, the values of the model, nothing of the bystander touched.
        var card = await CardAsync(app, client, permitId);
        var sources = card.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(373, sources.Count);
        Assert.Equal(373, sources.Select(s => s.GetProperty("naeCode").GetString()).Distinct().Count());
        Assert.Equal(2624, card.GetProperty("substanceRows").GetInt32());
        Assert.Equal(2624, sources.Sum(s => s.GetProperty("substances").GetArrayLength()));
        Assert.Equal(
            Synthetic.Model.SelectMany(m => m.Substances).Sum(s => s.TonsPerYear ?? 0m),
            card.GetProperty("totals").EnumerateArray().Sum(t => Dec(t.GetProperty("tonsPerYear"))));

        var other = await CardAsync(app, client, bystander);
        Assert.Equal(373, other.GetProperty("sources").GetArrayLength());
        Assert.Equal(2624, other.GetProperty("substanceRows").GetInt32());

        // The replaced rows are soft-deleted (history kept), not physically gone: 373 + 2,624 per generation.
        await using var db = new EcrDbContext(Options());
        var deleted = await db.RegistryEntries.CountAsync(e => e.IsDeleted && e.DeletedByUserId != null && e.DeletedAt != null
            && (e.Code != null) && db.RegistryDefs.Any(d => d.Id == e.RegistryDefId && (d.Code == AirLimitsSchema.SourcesRegistry || d.Code == AirLimitsSchema.SubstancesRegistry)));
        Assert.True(deleted >= 373 + 2624, $"soft-deleted air rows: {deleted}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Replace__a_reimport_for_one_area_removes_the_permits_rows_of_the_other_area_and_leaves_other_permits_alone()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var neighbour = await NewPermitAsync(client, app);
        var small = Small(Synthetic.Bytes, 40);

        // ✎ AIR-ON-AIR: the region and BOTH its areas are in the NAE tree (as Atyrau on live), so «Offshore» / «Onshore» map to
        // two NAE areas; an area the tree region does not have would be matched by region only (AirScopeMatcherTests).
        await using (var db = new EcrDbContext(Options()))
        {
            var defId = (await db.RegistryDefs.AsNoTracking().SingleAsync(d => d.Code == NaeTreeSchema.RegistryCode)).Id;
            async Task<long> NodeAsync(string code, string level, long? parent)
                => (await ReadAsync(app, await client.PostAsJsonAsync(
                    new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries", UriKind.Relative),
                    new { id = (long?)null, registryDefId = defId, code, display = new { values = new Dictionary<string, string> { ["en"] = code } }, parentEntryId = parent, levelCode = level, values = new Dictionary<string, object?>() })))
                    .GetProperty("id").GetInt64();
            var regionNode = await NodeAsync($"R_{region}", NaeTreeSchema.LevelRegion, null);
            await NodeAsync($"A_{region}_OFFSHORE", NaeTreeSchema.LevelArea, regionNode);
            await NodeAsync($"A_{region}_ONSHORE", NaeTreeSchema.LevelArea, regionNode);
        }

        var offshore = await ResolveAsync(app, client, permitId, region, "OFFSHORE", small);
        var inOffshore = await ApplyBytesAsync(app, client, permitId, small, new { region, area = "OFFSHORE", resolutions = offshore });
        var onshore = await ResolveAsync(app, client, permitId, region, "ONSHORE", small);
        var otherRegion = NewRegion();
        var theirs = await ResolveAsync(app, client, neighbour, otherRegion, "OFFSHORE", small);
        await ApplyBytesAsync(app, client, neighbour, small, new { region = otherRegion, area = "OFFSHORE", resolutions = theirs });

        var sources = inOffshore.GetProperty("sources").GetInt32();
        var substances = inOffshore.GetProperty("substances").GetInt32();
        Assert.True(sources > 3 && substances > sources);
        var before = await IdsAsync(app, client, permitId, "OFFSHORE");
        Assert.Equal(sources, before.Count(i => i.Kind == "source"));

        // ✎ D-569 (P-1123-1, was «the OFFSHORE rows survive»): the last uploaded table is the only current one — re-importing the
        // ONSHORE file replaces EVERY row of the permit: the OFFSHORE rows are removed (soft-deleted), the other permit's rows stay.
        var replaced = await ApplyBytesAsync(app, client, permitId, small, new { region, area = "ONSHORE", resolutions = onshore });
        Assert.Equal(sources, replaced.GetProperty("replacedOwn").GetInt32());

        Assert.Empty(await IdsAsync(app, client, permitId, "OFFSHORE"));
        var cardNow = await CardAsync(app, client, permitId);
        Assert.Equal(sources, cardNow.GetProperty("sources").GetArrayLength());
        Assert.Equal(substances, cardNow.GetProperty("substanceRows").GetInt32());
        await using (var check = new EcrDbContext(Options()))
        {
            var ids = before.Select(b => b.Id).ToList();
            Assert.Equal(ids.Count, await check.RegistryEntries.CountAsync(e => ids.Contains(e.Id) && e.IsDeleted));
        }

        var neighbourCard = await CardAsync(app, client, neighbour);
        Assert.Equal(sources, neighbourCard.GetProperty("sources").GetArrayLength());
        Assert.Equal(substances, neighbourCard.GetProperty("substanceRows").GetInt32());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Replace__set_based_delete_leaves_the_same_trace_as_deleting_entry_by_entry()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var small = Small(Synthetic.Bytes, 40);

        // Two identical permits in two regions. A is cleaned the old way (DELETE per entry, substances first), B by the import.
        var regionA = NewRegion();
        var regionB = NewRegion();
        var permitA = await NewPermitAsync(client, app);
        var permitB = await NewPermitAsync(client, app);
        await ApplyBytesAsync(app, client, permitA, small, new { region = regionA, area = "OFFSHORE", resolutions = await ResolveAsync(app, client, permitA, regionA, "OFFSHORE", small) });
        await ApplyBytesAsync(app, client, permitB, small, new { region = regionB, area = "OFFSHORE", resolutions = await ResolveAsync(app, client, permitB, regionB, "OFFSHORE", small) });
        var oldA = await IdsAsync(app, client, permitA, "OFFSHORE");
        var oldB = await IdsAsync(app, client, permitB, "OFFSHORE");
        Assert.Equal(oldA.Count, oldB.Count);

        foreach (var row in oldA.Where(r => r.Kind == "substance").Concat(oldA.Where(r => r.Kind == "source")))
        {
            var code = row.Kind == "source" ? AirLimitsSchema.SourcesRegistry : AirLimitsSchema.SubstancesRegistry;
            var gone = await client.DeleteAsync(new Uri($"/api/v1/registries/{code}/entries/{row.Id}", UriKind.Relative));
            Assert.True(gone.IsSuccessStatusCode, $"{(int)gone.StatusCode}: {await gone.Content.ReadAsStringAsync()} | {app.ErrorsText}");
        }

        await ApplyBytesAsync(app, client, permitB, small, new { region = regionB, area = "OFFSHORE" });

        await using var db = new EcrDbContext(Options());
        var a = await TraceAsync(db, oldA.Select(r => r.Id).ToList());
        var b = await TraceAsync(db, oldB.Select(r => r.Id).ToList());
        Assert.Equal(a, b);
        Assert.Equal(oldA.Count, a.Count(t => t.StartsWith("audit|", StringComparison.Ordinal)));
        Assert.Equal(oldA.Count, a.Count(t => t.StartsWith("entry|", StringComparison.Ordinal)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Apply__a_failure_after_the_deletes_and_inserts_rolls_everything_back()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql) { ExtraServices = s => s.AddScoped<IAuditWriter>(sp => new FailingImportAudit(ActivatorUtilities.CreateInstance<AuditWriter>(sp))) };
        using var client = await SignedInAsync(app, Admin);
        var small = Small(Synthetic.Bytes, 40);
        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var resolutions = await ResolveAsync(app, client, permitId, region, "OFFSHORE", small);

        // First import fails at the very last step: not a source, a substance or a NAE node of the region may remain.
        FailingImportAudit.Armed = true;
        try
        {
            using var refused = await PostFileAsync(client, Apply(permitId), small, new { region, area = "OFFSHORE", resolutions });
            Assert.False(refused.IsSuccessStatusCode);
        }
        finally
        {
            FailingImportAudit.Armed = false;
        }

        Assert.Equal(0, (await CardAsync(app, client, permitId)).GetProperty("sources").GetArrayLength());
        var tree = await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/tree", UriKind.Relative)));
        Assert.DoesNotContain(tree.GetProperty("nodes").EnumerateArray(), n => (n.GetProperty("code").GetString() ?? "").Contains($"_{region}_", StringComparison.Ordinal));

        // A good import, then a replace that fails after its deletes and inserts: the first generation is still there, alive.
        await ApplyBytesAsync(app, client, permitId, small, new { region, area = "OFFSHORE", resolutions });
        var before = await IdsAsync(app, client, permitId, "OFFSHORE");
        FailingImportAudit.Armed = true;
        try
        {
            using var refused = await PostFileAsync(client, Apply(permitId), small, new { region, area = "OFFSHORE" });
            Assert.False(refused.IsSuccessStatusCode);
        }
        finally
        {
            FailingImportAudit.Armed = false;
        }

        var after = await IdsAsync(app, client, permitId, "OFFSHORE");
        Assert.Equal(before.Select(b => b.Id).Order(), after.Select(a => a.Id).Order());
        await using var db = new EcrDbContext(Options());
        var ids = before.Select(b => b.Id).ToList();
        Assert.Equal(0, await db.RegistryEntries.CountAsync(e => ids.Contains(e.Id) && e.IsDeleted));
    }

    private sealed record RowId(string Kind, long Id);

    private static async Task<List<RowId>> IdsAsync(EcrApiFactory app, HttpClient client, long permitId, string area)
    {
        var card = await CardAsync(app, client, permitId);
        var rows = new List<RowId>();
        foreach (var source in card.GetProperty("sources").EnumerateArray()
                     .Where(s => string.Equals(s.GetProperty("area").GetString(), area, StringComparison.OrdinalIgnoreCase)))
        {
            rows.Add(new RowId("source", source.GetProperty("id").GetInt64()));
            rows.AddRange(source.GetProperty("substances").EnumerateArray().Select(s => new RowId("substance", s.GetProperty("id").GetInt64())));
        }

        return rows;
    }

    /// <summary>The shape of what deleting these entries left behind, without the ids and codes that differ per permit.</summary>
    private static async Task<List<string>> TraceAsync(EcrDbContext db, List<long> ids)
    {
        var trace = new List<string>();
        foreach (var e in await db.RegistryEntries.AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync())
        {
            trace.Add($"entry|deleted={e.IsDeleted}|by={e.DeletedByUserId}|stamped={e.DeletedAt != null}");
        }

        foreach (var k in await db.RegistryEntryKeys.AsNoTracking().Where(k => ids.Contains(k.RegistryEntryId)).ToListAsync())
        {
            trace.Add($"key|live={k.IsLive}");
        }

        var low = (int)ids.Min();
        var high = (int)ids.Max();
        var idSet = ids.Select(i => (int)i).ToHashSet();
        var audits = (await db.Database.SqlQuery<AuditShape>(
            $"SELECT EntityId, EntityType, Operation, CAST(ChangeClass AS int) AS ChangeClass, ChangeReason, ChangedByUserId, OldJson FROM aud.StructureChange WHERE EntityType = N'dic.RegistryEntry' AND Operation = N'Delete' AND EntityId BETWEEN {low} AND {high}")
            .ToListAsync()).Where(r => idSet.Contains(r.EntityId)).ToList();        foreach (var audit in audits)
        {
            var old = JsonDocument.Parse(audit.OldJson ?? "{}").RootElement;
            trace.Add($"audit|{audit.EntityType}|{audit.Operation}|{audit.ChangeClass}|{audit.ChangeReason}|{audit.ChangedByUserId}|{string.Join(",", old.EnumerateObject().Select(p => p.Name).Order())}");
        }

        trace.Sort(StringComparer.Ordinal);
        return trace;
    }

    private sealed class AuditShape
    {
        public int EntityId { get; set; }
        public string EntityType { get; set; } = string.Empty;
        public string Operation { get; set; } = string.Empty;
        public int ChangeClass { get; set; }
        public string? ChangeReason { get; set; }
        public int ChangedByUserId { get; set; }
        public string? OldJson { get; set; }
    }

    /// <summary>The first <paramref name="sourceRows"/> data rows of the golden table: a small file with the same layout.</summary>
    private static byte[] Small(byte[] bytes, int sourceRows)
    {
        using var input = new MemoryStream(bytes);
        using var workbook = new ClosedXML.Excel.XLWorkbook(input);
        var sheet = workbook.Worksheets.First();
        var first = Synthetic.FirstSourceRow + sourceRows;
        var last = sheet.LastRowUsed()!.RowNumber();
        if (last >= first)
        {
            sheet.Rows(first, last).Delete();
        }

        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }

    private static async Task<JsonElement> ApplyBytesAsync(EcrApiFactory app, HttpClient client, long permitId, byte[] bytes, object options)
        => await ReadAsync(app, await PostFileAsync(client, Apply(permitId), bytes, options));

    private static async Task<object[]> ResolveAsync(EcrApiFactory app, HttpClient client, long permitId, string region, string area, byte[] bytes)
    {
        var preview = (await ReadAsync(app, await PostFileAsync(client, Preview(permitId), bytes, new { region, area }))).GetProperty("preview");
        return [.. preview.GetProperty("missing").EnumerateArray()
            .Select(m => (object)new { kind = "nae", code = m.GetProperty("code").GetString(), action = "create", createUnder = siteNodeId.ToString(CultureInfo.InvariantCulture) })];
    }

    /// <summary>Delegates to the real audit writer, except that the final import record throws while <see cref="Armed"/>.</summary>
    private sealed class FailingImportAudit(IAuditWriter inner) : IAuditWriter
    {
        public static volatile bool Armed;

        public Task WriteCellChangesAsync(IReadOnlyList<CellChangeRecord> changes, CancellationToken ct) => inner.WriteCellChangesAsync(changes, ct);

        public Task WriteStructureChangeAsync(StructureChangeRecord change, CancellationToken ct)
            => Armed && change.Operation == "AirLimitsImport"
                ? throw new InvalidOperationException("Injected failure after the deletes and inserts.")
                : inner.WriteStructureChangeAsync(change, ct);

        public Task WriteStructureChangesAsync(IReadOnlyList<StructureChangeRecord> changes, CancellationToken ct) => inner.WriteStructureChangesAsync(changes, ct);

        public Task WriteSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct) => inner.WriteSecurityEventAsync(evt, ct);

        public Task WriteSecurityEventsAsync(IReadOnlyList<SecurityEventRecord> events, CancellationToken ct) => inner.WriteSecurityEventsAsync(events, ct);

        public Task WriteIndependentSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct) => inner.WriteIndependentSecurityEventAsync(evt, ct);

        public Task WritePublicationEventAsync(PublicationEventRecord evt, CancellationToken ct) => inner.WritePublicationEventAsync(evt, ct);
    }

    // ---------- scope codes, NAE ordinals, key conflicts, retire, DI ----------

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task ScopeCodes__lists_regions_and_areas_of_the_tree_and_follows_new_imports()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, Admin);
        using var reader = await SignedInAsync(app, "Registry.View");
        using var nobody = await SignedInAsync(app);
        var url = new Uri("/api/v1/air-limits/scope-codes", UriKind.Relative);

        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync(url)).StatusCode);

        var seeded = await ReadAsync(app, await reader.GetAsync(url));
        // The REGION group node carries RegionCode without AreaCode: it must not add a "no area" choice to a region that has areas.
        var atyrau = Assert.Single(seeded.GetProperty("regions").EnumerateArray(), r => r.GetProperty("code").GetString() == "ATYRAU");
        Assert.Equal("OFFSHORE", Assert.Single(atyrau.GetProperty("areas").EnumerateArray()).GetProperty("code").GetString());

        var region = NewRegion();
        var permitId = await NewPermitAsync(admin, app);
        var small = Small(Synthetic.Bytes, 40);
        await ApplyBytesAsync(app, admin, permitId, small, new { region, area = "ONSHORE", resolutions = await ResolveAsync(app, admin, permitId, region, "ONSHORE", small) });

        var after = await ReadAsync(app, await reader.GetAsync(url));
        var created = Assert.Single(after.GetProperty("regions").EnumerateArray(), r => r.GetProperty("code").GetString() == region);
        Assert.Equal("ONSHORE", Assert.Single(created.GetProperty("areas").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task ScopeCodes__a_region_node_without_nae_is_listed_with_its_area_nodes()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        await using var db = new EcrDbContext(Options());
        var defId = (await db.RegistryDefs.AsNoTracking().SingleAsync(d => d.Code == NaeTreeSchema.RegistryCode)).Id;
        var region = NewRegion();

        async Task<long> NodeAsync(string code, string level, long? parent, Dictionary<string, object?> values)
            => (await ReadAsync(app, await client.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries", UriKind.Relative),
                new { id = (long?)null, registryDefId = defId, code, display = new { values = new Dictionary<string, string> { ["en"] = $"Name {code}" } }, parentEntryId = parent, levelCode = level, values })))
                .GetProperty("id").GetInt64();

        var url = new Uri("/api/v1/air-limits/scope-codes", UriKind.Relative);
        var regionId = await NodeAsync($"R_{region}", NaeTreeSchema.LevelRegion, null, []);

        // A brand-new region with no NAE under it can be picked; it has no area yet, so its only choice is "no area".
        var bare = Assert.Single((await ReadAsync(app, await client.GetAsync(url))).GetProperty("regions").EnumerateArray(), r => r.GetProperty("code").GetString() == region);
        Assert.Equal($"Name R_{region}", bare.GetProperty("name").GetString());
        Assert.Equal(AirLimitsSchema.NoArea, Assert.Single(bare.GetProperty("areas").EnumerateArray()).GetProperty("code").GetString());

        // Its AREA nodes are its areas (named), and the "no area" choice disappears.
        await NodeAsync($"A_{region}_ONSHORE", NaeTreeSchema.LevelArea, regionId, []);
        var withArea = Assert.Single((await ReadAsync(app, await client.GetAsync(url))).GetProperty("regions").EnumerateArray(), r => r.GetProperty("code").GetString() == region);
        var area = Assert.Single(withArea.GetProperty("areas").EnumerateArray());
        Assert.Equal(("ONSHORE", $"Name A_{region}_ONSHORE"), (area.GetProperty("code").GetString(), area.GetProperty("name").GetString()));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task ScopeCodes__region_and_area_nodes_with_own_codes_give_one_offshore_and_the_source_derives_the_same_codes()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        await using var db = new EcrDbContext(Options());
        var defId = (await db.RegistryDefs.AsNoTracking().SingleAsync(d => d.Code == NaeTreeSchema.RegistryCode)).Id;
        var region = NewRegion();

        async Task<long> NodeAsync(string code, string level, long? parent, Dictionary<string, object?> values)
            => (await ReadAsync(app, await client.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries", UriKind.Relative),
                new { id = (long?)null, registryDefId = defId, code, display = new { values = new Dictionary<string, string> { ["en"] = $"Name {code}" } }, parentEntryId = parent, levelCode = level, values })))
                .GetProperty("id").GetInt64();

        // The e2e shape: the REGION node is `<X>_R` (no «R_» prefix) and carries RegionCode; AREA carries AreaCode.
        var regionId = await NodeAsync($"{region}_R", NaeTreeSchema.LevelRegion, null, new() { ["RegionCode"] = region });
        var areaId = await NodeAsync($"{region}_OFF", NaeTreeSchema.LevelArea, regionId, new() { ["AreaCode"] = "OFFSHORE" });
        var siteId = await NodeAsync($"{region}_S", NaeTreeSchema.LevelSite, areaId, []);
        var sourceId = await NodeAsync($"{region}_N", NaeTreeSchema.LevelSource, siteId, new() { ["NaeCode"] = "8801", ["RegionCode"] = "BAD" });

        var url = new Uri("/api/v1/air-limits/scope-codes", UriKind.Relative);
        var listed = Assert.Single((await ReadAsync(app, await client.GetAsync(url))).GetProperty("regions").EnumerateArray(), r => r.GetProperty("code").GetString() == region);
        Assert.Equal(["OFFSHORE"], listed.GetProperty("areas").EnumerateArray().Select(a => a.GetProperty("code").GetString()));

        var values = (await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries/{sourceId}", UriKind.Relative)))).GetProperty("values");
        Assert.Equal((region, "OFFSHORE"), (values.GetProperty("RegionCode").GetString(), values.GetProperty("AreaCode").GetString()));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Provision__a_missing_shared_registry_is_named_before_anything_is_written_and_a_retry_succeeds()
    {
        await PrepareAsync();
        await using var db = new EcrDbContext(Options());
        var before = await db.PermitTypeDefs.AsNoTracking().Where(p => p.Code == AirLimitsSchema.TypeCode).Select(p => new { p.Id, p.Version, p.Status }).ToListAsync();

        var missing = $"NO_SUBST_{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        using (var broken = new EcrApiFactory(sql) { ExtraServices = s => s.AddSingleton(new AirLimitsSettings(NaeTreeSchema.RegistryCode, missing, AirTestSettings.RegionRegistry, AirTestSettings.AreaRegistry)) })
        {
            using var client = await SignedInAsync(broken, Admin);
            using var refused = await client.PostAsync(new Uri("/api/v1/air-limits/provision", UriKind.Relative), null);
            var text = await refused.Content.ReadAsStringAsync();
            Assert.True(refused.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)refused.StatusCode}: {text}");
            Assert.Contains("err.ECR-PRM-0422.sharedRegistryUnknown", text, StringComparison.Ordinal);
            Assert.Contains(missing, text, StringComparison.Ordinal);
        }

        // Nothing changed: the same type rows (no new draft, no new version).
        var after = await db.PermitTypeDefs.AsNoTracking().Where(p => p.Code == AirLimitsSchema.TypeCode).Select(p => new { p.Id, p.Version, p.Status }).ToListAsync();
        Assert.Equal(before, after);

        // With the prerequisites in place the same call succeeds and stays idempotent.
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, Admin);
        var report = await ReadAsync(app, await admin.PostAsync(new Uri("/api/v1/air-limits/provision", UriKind.Relative), null));
        Assert.True(report.GetProperty("published").GetBoolean(), report.ToString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task NaeNodes_left_by_an_import_are_removable_through_the_existing_delete_path_once_their_rows_are_gone()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var small = Small(Synthetic.Bytes, 40);
        await ApplyBytesAsync(app, client, permitId, small, new { region, area = "OFFSHORE", resolutions = await ResolveAsync(app, client, permitId, region, "OFFSHORE", small) });
        var card = await CardAsync(app, client, permitId);
        var source = card.GetProperty("sources")[0];
        var nodeId = source.GetProperty("naeEntryId").GetInt64();
        var nodeUrl = new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries/{nodeId}", UriKind.Relative);

        // "Undeletable": the node is still referenced by the permit's AIR_SOURCES row - 409 entryReferenced, and where-used names the permit.
        using (var blocked = await client.DeleteAsync(nodeUrl))
        {
            var text = await blocked.Content.ReadAsStringAsync();
            Assert.True(blocked.StatusCode == HttpStatusCode.Conflict, $"{(int)blocked.StatusCode}: {text}");
            Assert.Contains("err.ECR-REG-0409.entryReferenced", text, StringComparison.Ordinal);
        }

        var refs = await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries/{nodeId}/references", UriKind.Relative)));
        Assert.Equal(permitId, Assert.Single(refs.GetProperty("items").EnumerateArray()).GetProperty("permitId").GetInt64());

        // Remove the referencing rows through the ordinary delete (substances, then the source): the node then deletes cleanly.
        foreach (var substance in source.GetProperty("substances").EnumerateArray())
        {
            using var gone = await client.DeleteAsync(new Uri($"/api/v1/registries/{AirLimitsSchema.SubstancesRegistry}/entries/{substance.GetProperty("id").GetInt64()}", UriKind.Relative));
            Assert.True(gone.IsSuccessStatusCode, await gone.Content.ReadAsStringAsync());
        }

        using (var gone = await client.DeleteAsync(new Uri($"/api/v1/registries/{AirLimitsSchema.SourcesRegistry}/entries/{source.GetProperty("id").GetInt64()}", UriKind.Relative)))
        {
            Assert.True(gone.IsSuccessStatusCode, await gone.Content.ReadAsStringAsync());
        }

        using (var deleted = await client.DeleteAsync(nodeUrl))
        {
            Assert.True(deleted.IsSuccessStatusCode, $"{(int)deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync()}");
        }

        await using var db = new EcrDbContext(Options());
        var node = await db.RegistryEntries.AsNoTracking().SingleAsync(e => e.Id == nodeId);
        Assert.True(node.IsDeleted);
        Assert.All(await db.RegistryEntryKeys.AsNoTracking().Where(k => k.RegistryEntryId == nodeId).ToListAsync(), k => Assert.False(k.IsLive));
    }

    /// <summary>
    /// ⛔ S-5 (аудит 2026-11-10, правило C4): «де використано» вузла НАЕ називає дозвіл (номер, строки) лише тому, хто
    /// читає реєстр шапки дозволу. Той самий запит, той самий вузол; відрізняються лише право/грант/заборона на реєстр шапки.
    /// </summary>
    /// <remarks>
    /// Доказ без мутації доступу: до фіксу обробник перевіряв лише запитаний довідник (дерево НАЕ), і читач із Deny на
    /// реєстр шапки та читач із грантом лише на дерево отримували <c>permitNumber</c> — тест падав на «дозвіл з реєстру,
    /// який читач не бачить».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "C4")]
    public async Task WhereUsed__names_a_permit_only_to_a_reader_of_the_permit_header_registry()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var permitId = await NewPermitAsync(admin, app);
        var small = Small(Synthetic.Bytes, 40);
        await ApplyBytesAsync(app, admin, permitId, small, new { region, area = "OFFSHORE", resolutions = await ResolveAsync(app, admin, permitId, region, "OFFSHORE", small) });
        var nodeId = (await CardAsync(app, admin, permitId)).GetProperty("sources")[0].GetProperty("naeEntryId").GetInt64();
        var refs = new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries/{nodeId}/references", UriKind.Relative);

        int headerRegistryId;
        int naeRegistryId;
        await using (var db = new EcrDbContext(Options()))
        {
            headerRegistryId = await db.RegistryEntries.AsNoTracking().Where(e => e.Id == permitId).Select(e => e.RegistryDefId).SingleAsync();
            naeRegistryId = await db.RegistryDefs.AsNoTracking().Where(d => d.Code == NaeTreeSchema.RegistryCode).Select(d => d.Id).SingleAsync();
        }

        // Контроль 1: право Registry.View без заборон — дозвіл названо.
        using (var viewer = await SignedInAsync(app, "Registry.View"))
        {
            AssertNamesPermit(await ReadAsync(app, await viewer.GetAsync(refs)), permitId);
        }

        // Той самий читач + Deny на реєстр шапки дозволу: вузол НАЕ читається (200), але дозволу в ньому немає.
        using (var denied = await SignedWithGrantsAsync(app, ["Registry.View"], (naeRegistryId, false), (headerRegistryId, true)))
        {
            AssertNoPermit(await ReadAsync(app, await denied.GetAsync(refs)), permitId);
        }

        // Контроль 2: без права, ресурсні гранти Read на дерево НАЕ і на реєстр шапки — дозвіл названо.
        using (var granted = await SignedWithGrantsAsync(app, [], (naeRegistryId, false), (headerRegistryId, false)))
        {
            AssertNamesPermit(await ReadAsync(app, await granted.GetAsync(refs)), permitId);
        }

        // Грант лише на дерево НАЕ (реєстр шапки не відкрито): вузол читається, дозвіл — ні.
        using (var treeOnly = await SignedWithGrantsAsync(app, [], (naeRegistryId, false)))
        {
            AssertNoPermit(await ReadAsync(app, await treeOnly.GetAsync(refs)), permitId);
        }

        static void AssertNamesPermit(JsonElement body, long permitId)
        {
            var use = Assert.Single(body.GetProperty("items").EnumerateArray());
            Assert.Equal(permitId, use.GetProperty("permitId").GetInt64());
            Assert.Equal(1, body.GetProperty("total").GetInt32());
        }

        static void AssertNoPermit(JsonElement body, long permitId)
        {
            Assert.True(
                body.GetProperty("items").GetArrayLength() == 0,
                $"дозвіл з реєстру, який читач не бачить, потрапив у «де використано»: {body}");
            Assert.Equal(0, body.GetProperty("total").GetInt32());
            Assert.DoesNotContain(permitId.ToString(CultureInfo.InvariantCulture), body.GetProperty("items").GetRawText(), StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task NaeNodes_created_by_the_import_get_distinct_ordinals_after_their_siblings()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var region = NewRegion();
        var permitId = await NewPermitAsync(client, app);
        var small = Small(Synthetic.Bytes, 40);
        var applied = await ApplyBytesAsync(app, client, permitId, small, new { region, area = "OFFSHORE", resolutions = await ResolveAsync(app, client, permitId, region, "OFFSHORE", small) });
        Assert.True(applied.GetProperty("createdNae").GetInt32() > 3);

        await using var db = new EcrDbContext(Options());
        var siblings = await db.RegistryEntries.AsNoTracking().Where(e => e.ParentEntryId == siteNodeId && !e.IsDeleted).ToListAsync();
        var mine = siblings.Where(e => e.Code.Contains($"_{region}_", StringComparison.Ordinal)).ToList();
        Assert.Equal(applied.GetProperty("createdNae").GetInt32(), mine.Count);
        Assert.All(mine, e => Assert.True(e.Ordinal > 0, $"{e.Code} has ordinal {e.Ordinal}"));
        Assert.Equal(mine.Count, mine.Select(e => e.Ordinal).Distinct().Count());
        var others = siblings.Except(mine).Select(e => e.Ordinal).DefaultIfEmpty(0).Max();
        Assert.True(mine.Min(e => e.Ordinal) > others, "new nodes are appended after the existing siblings");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task NaeTree__a_second_node_with_the_same_business_key_is_409_keyWindowOverlap_and_retiring_keeps_isActive()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        await using var db = new EcrDbContext(Options());
        var defId = (await db.RegistryDefs.AsNoTracking().SingleAsync(d => d.Code == NaeTreeSchema.RegistryCode)).Id;
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var naeCode = $"K{tag}";

        Task<HttpResponseMessage> Post(string code, long? id = null)
            => client.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries", UriKind.Relative),
                new
                {
                    id,
                    registryDefId = defId,
                    code,
                    display = new { values = new Dictionary<string, string> { ["en"] = code } },
                    parentEntryId = (long?)siteNodeId,
                    levelCode = NaeTreeSchema.LevelSource,
                    values = new Dictionary<string, object?>
                    {
                        [NaeTreeSchema.NaeCodeField] = naeCode,
                        [NaeTreeSchema.RegionField] = "KEYREG",
                        [NaeTreeSchema.AreaField] = "OFFSHORE",
                    },
                });

        var first = await Post($"N_KEYREG_{tag}_A");
        var created = await ReadAsync(app, first);

        // Same (NaeCode, RegionCode, AreaCode) under another technical code: a real 409 from the real endpoint.
        using var clash = await Post($"N_KEYREG_{tag}_B");
        var text = await clash.Content.ReadAsStringAsync();
        Assert.True(clash.StatusCode == HttpStatusCode.Conflict, $"{(int)clash.StatusCode}: {text} | {app.ErrorsText}");
        var problem = JsonDocument.Parse(text).RootElement;

        // ✎ NAE node types (human 03.11, Q3): the manual path checks the number in its region/area first — 409 ECR-REG-4094 with
        // the holder; the composite key (4092) stays the backstop and answers the retired-node case below.
        Assert.Equal("ECR-REG-4094", problem.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-REG-4094.naeCodeTaken", problem.GetProperty("messageKey").GetString());
        Assert.Equal($"N_KEYREG_{tag}_A", problem.GetProperty("entryCode").GetString());

        // Retiring closes the validity window; it does NOT clear IsActive (that flag is the "enabled" switch used by the AF sync
        // policy). "Retired" is therefore derived from validTo, not from isActive.
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var retire = await client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/entries/{created.GetProperty("id").GetInt64()}/validity", UriKind.Relative),
            new { from = (DateOnly?)null, to = yesterday });
        Assert.True(retire.IsSuccessStatusCode, $"{(int)retire.StatusCode}: {await retire.Content.ReadAsStringAsync()}");
        var id = created.GetProperty("id").GetInt64();
        var entry = await db.RegistryEntries.AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.Equal(yesterday, entry.ValidTo);
        Assert.True(entry.IsActive);
        Assert.False(entry.IsValidOn(DateOnly.FromDateTime(DateTime.UtcNow)));

        // Finding (documented, not changed): a node created through the generic upsert has an OPEN window, so it still overlaps the
        // retired node's closed one - the key is reusable only when the new node's window starts after the old one ends
        // (SetValidity / the AF sync), not through a plain create.
        using var again = await Post($"N_KEYREG_{tag}_C");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("err.ECR-REG-4092.keyWindowOverlap", JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("messageKey").GetString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Di__every_air_limits_and_nae_service_resolves()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var scope = app.Services.CreateScope();
        var assembly = typeof(AirLimitsSchema).Assembly;
        var namespaces = new[] { "Ecr.Application.Permits.AirLimits", "Ecr.Application.Registries.Nae", "Ecr.Application.RegistryImport" };
        var suffixes = new[] { "Handler", "Provisioner", "Service", "Reader", "Resolver", "Target", "Accessor" };
        var types = assembly.GetExportedTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && namespaces.Contains(t.Namespace) && suffixes.Any(s => t.Name.EndsWith(s, StringComparison.Ordinal)) && t.Name != "ImportFieldReader")
            .ToList();
        Assert.True(types.Count >= 10, $"found only {types.Count} candidate types");

        var failures = new List<string>();
        foreach (var type in types)
        {
            try
            {
                var viaSelf = scope.ServiceProvider.GetService(type);
                var viaInterface = type.GetInterfaces().SelectMany(i => scope.ServiceProvider.GetServices(i)).Any(s => s?.GetType() == type);
                Assert.True(viaSelf is not null || viaInterface);
            }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
            {
                failures.Add($"{type.Name}: {ex.Message}");
            }
            catch (Xunit.Sdk.XunitException)
            {
                failures.Add($"{type.Name}: not registered");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.NotEmpty(scope.ServiceProvider.GetServices<Ecr.Application.RegistryImport.IReferenceResolver>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<Ecr.Application.RegistryImport.IRegistryImportTarget>());
    }

    // ---------- helpers ----------

    private const string Password = "Api-Air-Limits-2026!";

    private DbContextOptions<EcrDbContext> Options() => new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options;

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, params string[] permissions)
    {
        var name = $"air_{Guid.NewGuid():N}"[..20];
        await using (var db = new EcrDbContext(Options()))
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Air limits test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync();
        }

        var client = app.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(15);
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>S-5: користувач із правами <paramref name="permissions"/> і ресурсними грантами Read (або Deny) на довідники.</summary>
    private async Task<HttpClient> SignedWithGrantsAsync(
        EcrApiFactory app, string[] permissions, params (int RegistryDefId, bool Deny)[] grants)
    {
        var name = $"air_{Guid.NewGuid():N}"[..20];
        await using (var db = new EcrDbContext(Options()))
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "S-5 reader" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            foreach (var (registryDefId, deny) in grants)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Registry, registryDefId, GrantLevel.Read, isDeny: deny));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync();
        }

        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private const string Substances = "LAND_AIR_SUBSTANCE";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static decimal Dec(JsonElement e)
        => e.ValueKind == JsonValueKind.String ? decimal.Parse(e.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture) : e.GetDecimal();

    private static string Preview(long permitId) => $"/api/v1/permits/{permitId}/air-limits/import/preview";

    private static string Apply(long permitId) => $"/api/v1/permits/{permitId}/air-limits/import/apply";

    /// <summary>The AIR type's own table that provisioning must not touch.</summary>
    private const string EmissionLimitsTable = "EMISSION_LIMITS";

    /// <summary>Region registry the REGION scope column points at by default.</summary>
    private const string Regions = AirTestSettings.RegionRegistry;

    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> RegionPool = new();

    /// <summary>A fresh region: an entry of the Region registry (code = name) that no NAE node and no other test uses yet.</summary>
    private static string NewRegion()
        => RegionPool.TryDequeue(out var code) ? code : throw new InvalidOperationException("The region pool of the fixture is exhausted.");

    private static byte[] Edit(byte[] bytes, string column, int row, string? value)
    {
        using var input = new MemoryStream(bytes);
        using var workbook = new ClosedXML.Excel.XLWorkbook(input);
        var cell = workbook.Worksheets.First().Cell($"{column}{row}");
        if (value is null)
        {
            cell.Clear();
        }
        else
        {
            cell.Value = value;
        }

        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }

    private static async Task<HttpResponseMessage> PostFileAsync(HttpClient client, string url, byte[] bytes, object request)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "table33.xlsx");
        content.Add(new StringContent(JsonSerializer.Serialize(request, Web)), "request");
        return await client.PostAsync(new Uri(url, UriKind.Relative), content);
    }

    private static async Task<JsonElement> ReadAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text} | {app.ErrorsText}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    private static async Task AssertErrorAsync(EcrApiFactory app, HttpResponseMessage response, HttpStatusCode status, string messageKey)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {text} | {app.ErrorsText}");
            Assert.Contains(messageKey, text, StringComparison.Ordinal);
        }
    }

    private static async Task<JsonElement> CardAsync(EcrApiFactory app, HttpClient client, long permitId)
        => await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/permits/{permitId}/air-limits", UriKind.Relative)));

    private static async Task<JsonElement> ApplyAsync(EcrApiFactory app, HttpClient client, long permitId, object options)
        => await ReadAsync(app, await PostFileAsync(client, Apply(permitId), Synthetic.Bytes, options));

    private static async Task<object[]> ResolveAllAsync(EcrApiFactory app, HttpClient client, long permitId, string region)
    {
        var preview = (await ReadAsync(app, await PostFileAsync(client, Preview(permitId), Synthetic.Bytes, new { region, area = "OFFSHORE" }))).GetProperty("preview");
        return [.. preview.GetProperty("missing").EnumerateArray()
            .Select(m => (object)new { kind = "nae", code = m.GetProperty("code").GetString(), action = "create", createUnder = siteNodeId.ToString(CultureInfo.InvariantCulture) })];
    }

    private static async Task<long> NewPermitAsync(HttpClient client, EcrApiFactory app)
    {
        var number = $"AIR-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        var created = await client.PostAsJsonAsync(
            new Uri("/api/v1/permits", UriKind.Relative),
            new { typeCode = AirLimitsSchema.TypeCode, number, location = (string?)null, issueDate = (string?)null, validFrom = "2026-01-01", validTo = "2031-01-01", reportingFlags = (object?)null });
        return (await ReadAsync(app, created)).GetProperty("id").GetInt64();
    }

    /// <summary>
    /// One-time per test run: the substance registry with the 55 synthetic codes, the NAE tree with the site node the new NAE are
    /// created under, and the provisioned permit type.
    /// </summary>
    private async Task PrepareAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (prepared)
            {
                return;
            }

            var fake = new FakeAf();
            using var app = new EcrApiFactory(sql) { ExtraServices = s => s.AddSingleton<INaeAfReader>(fake) };
            using var client = await SignedInAsync(app, Admin);

            // Substance registry: one entry E<code> per synthetic substance, SUBSTANCE_CODE without the zero padding.
            if ((await client.GetAsync(new Uri($"/api/v1/registries/{Substances}/definition", UriKind.Relative))).StatusCode == HttpStatusCode.NotFound)
            {
                await ReadAsync(app, await client.PostAsJsonAsync(
                    new Uri("/api/v1/registries", UriKind.Relative),
                    new { code = Substances, nameL10n = new Dictionary<string, string> { ["en"] = "Air substances" }, isTemporal = false }));
                await ReadAsync(app, await client.PutDefinitionAsync(
                    new Uri($"/api/v1/registries/{Substances}/definition", UriKind.Relative),
                    new
                    {
                        fields = new object[]
                        {
                            new
                            {
                                id = (int?)null, code = "SUBSTANCE_CODE", nameL10n = new { values = new Dictionary<string, string> { ["en"] = "Code" } },
                                dataType = "String", ordinal = 1, isRequired = true, isKey = true, lookupRegistryDefId = (int?)null, unitId = (int?)null,
                                systemRole = "substance.code",
                            },
                        },
                        rules = Array.Empty<object>(),
                        reason = "NAE N3 test registry",
                    }));
                var items = Synthetic.Model.SelectMany(m => m.Substances).Select(s => s.Code).Distinct()
                    .Select(c => new
                    {
                        clientRowId = c,
                        op = "upsert",
                        id = (long?)null,
                        code = $"E{int.Parse(c, CultureInfo.InvariantCulture)}",
                        baseVersion = (string?)null,
                        values = new Dictionary<string, object?> { ["SUBSTANCE_CODE"] = int.Parse(c, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) },
                    })
                    .ToArray();
                Assert.Equal(55, items.Length);
                var batch = await client.PostAsJsonAsync(new Uri($"/api/v1/registries/{Substances}/entries/batch?dryRun=false", UriKind.Relative), new { items });
                var batchText = await batch.Content.ReadAsStringAsync();
                Assert.True(batch.IsSuccessStatusCode && batchText.Contains("\"applied\":true", StringComparison.Ordinal), batchText);
            }

            // NAE tree with the standard AF snapshot; the site node is where the golden test creates its NAE.
            await ReadAsync(app, await client.PostAsJsonAsync(
                new Uri("/api/v1/nae-tree/af-import", UriKind.Relative),
                new { dataSourceId = 1, rootPath = FakeAf.Root, registryCode = NaeTreeSchema.RegistryCode, dryRun = false }));
            var tree = await ReadAsync(app, await client.GetAsync(new Uri($"/api/v1/registries/{NaeTreeSchema.RegistryCode}/tree", UriKind.Relative)));
            siteNodeId = tree.GetProperty("nodes").EnumerateArray()
                .First(n => n.GetProperty("levelCode").GetString() == "SITE").GetProperty("id").GetInt64();

            // ✎ AIR-ON-AIR: the Region registry (Land bootstrap on live, the fixture here) with the two real regions and a pool of
            // fresh regions — one per test (NewRegion), so tests stay isolated as with the old free-text region codes.
            var regionSeed = new List<(string Code, string Name)>();
            if ((await client.GetAsync(new Uri($"/api/v1/registries/{Regions}/definition", UriKind.Relative))).StatusCode == HttpStatusCode.NotFound)
            {
                await ReadAsync(app, await client.PostAsJsonAsync(
                    new Uri("/api/v1/registries", UriKind.Relative),
                    new { code = Regions, nameL10n = new Dictionary<string, string> { ["en"] = "Regions" }, isTemporal = false }));
                regionSeed.AddRange([("REG_001", "Atyrau"), ("REG_002", "Mangistau")]);
            }

            var pool = Enumerable.Range(0, 80).Select(_ => $"T{Guid.NewGuid():N}"[..10].ToUpperInvariant()).ToList();
            var regionItems = regionSeed
                .Concat(pool.Select(p => (Code: p, Name: p)))
                .Select(r => new { clientRowId = r.Code, op = "upsert", id = (long?)null, code = r.Code, baseVersion = (string?)null, values = new Dictionary<string, object?>(), name = r.Name })
                .ToArray();
            var regionBatch = await client.PostAsJsonAsync(new Uri($"/api/v1/registries/{Regions}/entries/batch?dryRun=false", UriKind.Relative), new { items = regionItems });
            var regionText = await regionBatch.Content.ReadAsStringAsync();
            Assert.True(regionBatch.IsSuccessStatusCode && regionText.Contains("\"applied\":true", StringComparison.Ordinal), regionText);
            foreach (var code in pool)
            {
                RegionPool.Enqueue(code);
            }

            // ✎ AIR-ON-AIR: as on live, the «Air emission permit» type AIR exists BEFORE provisioning, published, with its own
            // «Emission limits» table: provisioning must append the sources tables as a new version and leave that table alone.
            // ⚠ The startup step (AirTypeStartupStep) may have provisioned AIR already in this shared database (another class made the
            // NAE tree, the substances and a publisher): then the Land table is added as a new version, so the type looks like live.
            var existing = await client.GetAsync(new Uri("/api/v1/permit-types/AIR", UriKind.Relative));
            var limitsMissing = existing.StatusCode == HttpStatusCode.OK
                                && !(await ReadAsync(app, existing)).GetProperty("tables").EnumerateArray()
                                    .Any(t => t.GetProperty("code").GetString() == EmissionLimitsTable);
            if (existing.StatusCode == HttpStatusCode.NotFound || limitsMissing)
            {
                var name = new Dictionary<string, string> { ["en"] = "Air emission permit" };
                JsonElement created;
                List<object> tablesNow = [];
                if (limitsMissing)
                {
                    created = await ReadAsync(app, await client.PostAsync(new Uri("/api/v1/permit-types/AIR/new-version", UriKind.Relative), null));
                    tablesNow.AddRange(created.GetProperty("tables").EnumerateArray().Select(t => (object)t));
                }
                else
                {
                    created = await ReadAsync(app, await client.PostAsJsonAsync(
                        new Uri("/api/v1/permit-types", UriKind.Relative), new { code = "AIR", nameL10n = name, category = "Air" }));
                }

                var limits = new
                {
                    code = EmissionLimitsTable,
                    nameL10n = new Dictionary<string, string> { ["en"] = "Emission limits" },
                    order = 99,
                    columns = new object[]
                    {
                        new
                        {
                            code = "LIMIT_NOTE", nameL10n = new Dictionary<string, string> { ["en"] = "Note" }, dataType = "String",
                            unitId = (int?)null, required = true, key = true, group = (string?)null, precision = (int?)null, scale = (int?)null,
                            listScope = (string?)null, listRegistryCode = (string?)null, siblingTableCode = (string?)null, choices = (string[]?)null, order = 1,
                        },
                    },
                    rules = Array.Empty<object>(),
                };
                var draft = await ReadAsync(app, await client.PutAsJsonAsync(
                    new Uri("/api/v1/permit-types/AIR", UriKind.Relative),
                    new { rowVersion = created.GetProperty("rowVersion").GetString(), nameL10n = name, category = "Air", tables = tablesNow.Append(limits).ToArray(), rules = Array.Empty<object>() }));
                await ReadAsync(app, await client.PostAsJsonAsync(
                    new Uri("/api/v1/permit-types/AIR/publish", UriKind.Relative),
                    new { reason = "Land-like AIR type", rowVersion = draft.GetProperty("rowVersion").GetString() }));
            }

            await ReadAsync(app, await client.PostAsync(new Uri("/api/v1/air-limits/provision", UriKind.Relative), null));
            prepared = true;
        }
        finally
        {
            Gate.Release();
        }
    }

    private sealed class FakeAf : INaeAfReader
    {
        public const string Root = @"\\AF\ECR\ECR_01_Air Equipment";

        public Task<NaeAfSnapshot> ReadAsync(int dataSourceId, string rootPath, CancellationToken ct)
            => Task.FromResult(new NaeAfSnapshot(
            [
                new NaeAfElement($@"{Root}\Atyrau_Air", "Atyrau_Air", null, null, null, null, null),
                new NaeAfElement($@"{Root}\Atyrau_Air\Offshore\Island_A", "Island_A", null, null, null, null, null),
                new NaeAfElement($@"{Root}\Atyrau_Air\Offshore\Island_A\9001", "9001", "Seed NAE", null, null, "Atyrau", "Offshore"),
            ], true));
    }
}
