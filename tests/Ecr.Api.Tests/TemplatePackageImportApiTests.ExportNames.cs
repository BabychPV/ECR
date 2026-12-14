// tests/Ecr.Api.Tests/TemplatePackageImportApiTests.ExportNames.cs
using System.Net;
using System.Text.Json.Nodes;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ no-hardcode-templates (L-огляд #1208): «назва для розрахунків» і запасні імена рядка переживають експорт → імпорт пакета,
/// а недопустимі значення в пакеті — блокер сухого прогону, а не 500 у записі.
/// </summary>
public sealed partial class TemplatePackageImportApiTests
{
    private const string ExportRowKey = "F_C6_1_mass";

    /// <remarks>Мутація: не переносити <c>ExportName</c>/<c>ExportAliases</c> у <c>TemplatePackageDraftWriter</c> — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Назва_для_розрахунків_і_запасні_імена_переживають_експорт_і_імпорт()
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddExportRowAndPublishAsync(seeded.VersionId).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);

        var exported = ExportRow(package);
        Assert.Equal("C6_1_mass", exported["exportName"]!.GetValue<string>());
        Assert.Equal(2, exported["exportAliases"]!["C6_C10_mass"]!.GetValue<int>());

        var created = await ApplyAsync(client, package).ConfigureAwait(true);
        var versionId = created.GetProperty("templateVersionId").GetInt32();
        Assert.NotEqual(seeded.VersionId, versionId);

        await using var db = Context();
        var copy = await (from r in db.RowDefs.AsNoTracking()
                          join t in db.TableDefs on r.TableDefId equals t.Id
                          join s in db.SheetDefs on t.SheetDefId equals s.Id
                          where s.TemplateVersionId == versionId && r.RowKeyValue == ExportRowKey
                          select r).SingleAsync().ConfigureAwait(true);
        Assert.Equal("C6_1_mass", copy.ExportName);
        Assert.Equal(2, copy.ExportAliases["C6_C10_mass"]);
    }

    /// <remarks>Мутація: прибрати <c>RowExportRules.Validate</c> з <c>TemplatePackageGraph</c> — червоне.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Пакет_із_задовгою_назвою_чи_порожнім_запасним_ім_ям_блокується_сухим_прогоном(bool longName)
    {
        var seeded = await SeedAsync().ConfigureAwait(true);
        await AddExportRowAndPublishAsync(seeded.VersionId).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        var row = ExportRow(package);
        if (longName)
        {
            row["exportName"] = new string('x', 129);
        }
        else
        {
            row["exportAliases"] = new JsonObject { [" "] = 1 };
        }

        var plan = await JsonAsync(await PostAsync(client, package, dryRun: true).ConfigureAwait(true), HttpStatusCode.OK)
            .ConfigureAwait(true);

        Assert.Contains(
            plan.GetProperty("blockers").EnumerateArray(),
            b => b.GetProperty("kind").GetString() == "structureInvalid"
                 && b.GetProperty("location").GetString()!.EndsWith("/" + ExportRowKey, StringComparison.Ordinal));
    }

    private static JsonNode ExportRow(JsonNode package)
        => package["templateVersion"]!["sheets"]!.AsArray()
            .SelectMany(s => s!["tables"]!.AsArray())
            .SelectMany(t => t!["rows"]!.AsArray())
            .Single(r => r!["rowKey"]!.GetValue<string>() == ExportRowKey)!;

    private async Task AddExportRowAndPublishAsync(int versionId)
    {
        await using var db = Context();
        var tableId = await (from t in db.TableDefs
                             join s in db.SheetDefs on t.SheetDefId equals s.Id
                             where s.TemplateVersionId == versionId
                             select t.Id).SingleAsync().ConfigureAwait(false);
        var row = new RowDef(tableId, RowKey.Create(ExportRowKey), 1, Name("Row"), RowKind.Item);
        row.SetExportName("C6_1_mass");
        row.SetExportAliases(new Dictionary<string, int>(StringComparer.Ordinal) { ["C6_C10_mass"] = 2 });
        db.RowDefs.Add(row);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = await db.TemplateVersions.SingleAsync(v => v.Id == versionId).ConfigureAwait(false);
        version.Publish(1, Now);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
