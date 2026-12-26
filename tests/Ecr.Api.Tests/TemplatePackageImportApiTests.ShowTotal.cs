using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F193: the package of a template carries the switched-off total of a column; a package without the field means «shown».</summary>
public sealed partial class TemplatePackageImportApiTests
{
    private const string Density = "DENSITY";
    private const string Mass = "MASS";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F193")]
    public async Task A_switched_off_total_survives_export_and_import()
    {
        var versionId = await SeedTotalsAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, versionId).ConfigureAwait(true);

        Assert.False(ColumnOf(package, Density)["showTotal"]!.GetValue<bool>());

        // A column that shows its total has no such field: the package of a template without the setting is what it was before.
        Assert.False(ColumnOf(package, Mass).AsObject().ContainsKey("showTotal"));

        Assert.Equal((false, true), await ImportedAsync(client, package).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F193")]
    public async Task A_package_without_the_field_shows_every_total()
    {
        var versionId = await SeedTotalsAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, versionId).ConfigureAwait(true);
        Assert.True(ColumnOf(package, Density).AsObject().Remove("showTotal"), "The package does not carry the setting at all.");

        Assert.Equal((true, true), await ImportedAsync(client, package).ConfigureAwait(true));
    }

    /// <summary>A draft with two number columns; the total of the first is switched off.</summary>
    private async Task<int> SeedTotalsAsync()
    {
        var seeded = await SeedAsync().ConfigureAwait(false);
        await using var db = Context();
        var tableId = await db.TableDefs
            .Where(t => db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == seeded.VersionId))
            .Select(t => t.Id).SingleAsync().ConfigureAwait(false);
        db.ColumnDefs.Add(new ColumnDef(tableId, EcrCode.Create(Density), Name(Density), 10, CellDataType.Decimal));
        db.ColumnDefs.Add(new ColumnDef(tableId, EcrCode.Create(Mass), Name(Mass), 11, CellDataType.Decimal));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.ColumnDef SET ShowTotal = 0 WHERE TableDefId = {tableId} AND Code = {Density}").ConfigureAwait(false);
        return seeded.VersionId;
    }

    /// <summary>Imports the package as a new template and reads both settings from the structure of the new version.</summary>
    private static async Task<(bool Density, bool Mass)> ImportedAsync(HttpClient client, JsonNode package)
    {
        package["template"]!["code"] = package["template"]!["code"]!.GetValue<string>() + "T";
        var versionId = (await ApplyAsync(client, package).ConfigureAwait(false)).GetProperty("templateVersionId").GetInt32();
        var body = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/template-versions/{versionId}/structure", UriKind.Relative)).ConfigureAwait(false),
            System.Net.HttpStatusCode.OK).ConfigureAwait(false);
        var shown = body.GetProperty("sheets")[0].GetProperty("tables")[0].GetProperty("columns").EnumerateArray()
            .ToDictionary(c => c.GetProperty("code").GetString()!, c => c.GetProperty("showTotal").GetBoolean());
        return (shown[Density], shown[Mass]);
    }

    private static JsonNode ColumnOf(JsonNode package, string code)
        => package["templateVersion"]!["sheets"]![0]!["tables"]![0]!["columns"]!.AsArray()
            .Single(c => c!["code"]!.GetValue<string>() == code)!;
}
