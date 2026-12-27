using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// J01: the preview of a move names the unit and the registry a person knows, in the language of the request; an internal id says nothing.
/// </summary>
/// <remarks>Mutation: give the items of the plan to the report as they are in <c>MigrateDocumentVersionHandler</c> - red with the ids.</remarks>
[Collection("SqlServer")]
public sealed class VersionMigrationNamedValuesTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData("en", "% vol", "kg/m³", "Old list", "New list")]
    [InlineData("ru", "% об.", "кг/м3", "Старый список", "Новый список")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_preview_says_the_symbol_of_a_unit_and_the_name_of_a_registry(
        string language, string unitBefore, string unitAfter, string before, string after)
    {
        // A published version doesn't let its columns change: the target is published after the unit is set.
        var s = await new DocumentVersionMigrationTests(sql)
            .ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var percent = await db.Units.Where(u => u.Code == "pct_vol").Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            var density = await db.Units.Where(u => u.Code == "kg_per_m3").Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            (await db.ColumnDefs.SingleAsync(c => c.Id == s.Doc.ColumnDefIds[1]).ConfigureAwait(true)).SetUnit(percent);
            (await db.ColumnDefs.SingleAsync(c => c.Id == s.TargetColumns["C2"]).ConfigureAwait(true)).SetUnit(density);

            var old = new RegistryDef(EcrCode.Create($"OLD_{Guid.NewGuid():N}"[..20]), Name("Old list", "Старый список"), isTemporal: false);
            var next = new RegistryDef(EcrCode.Create($"NEW_{Guid.NewGuid():N}"[..20]), Name("New list", "Новый список"), isTemporal: false);
            db.RegistryDefs.AddRange(old, next);
            await db.SaveChangesAsync().ConfigureAwait(true);

            Header(s.Doc.TemplateVersionId, old.Id);
            Header(s.TargetVersionId, next.Id);
            await db.SaveChangesAsync().ConfigureAwait(true);

            (await db.TemplateVersions.SingleAsync(v => v.Id == s.TargetVersionId).ConfigureAwait(true))
                .Publish(1, new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync().ConfigureAwait(true);

            void Header(int versionId, int registryId)
            {
                var field = new HeaderFieldDef(versionId, EcrCode.Create($"PLACE_{s.Tag}"), Name("Place", "Место"), 0, CellDataType.Lookup);
                field.SetLookup(registryId);
                db.HeaderFieldDefs.Add(field);
            }
        }

        using var app = new EcrApiFactory(sql);
        using var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(true);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        using var response = await DocumentVersionMigrationTests.PostAsync(client, s, "Safe", dryRun: true).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body} {app.ErrorsText}");

        using var report = JsonDocument.Parse(body);
        Assert.Equal((unitBefore, unitAfter), Change("UnitId"));
        Assert.Equal((before, after), Change("LookupRegistryDefId"));

        (string? Before, string? After) Change(string field)
        {
            var item = Assert.Single(report.RootElement.GetProperty("items").EnumerateArray(), i => i.GetProperty("field").GetString() == field);
            return (item.GetProperty("oldValue").GetString(), item.GetProperty("newValue").GetString());
        }
    }

    private static LocalizedText Name(string en, string ru) => new(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru });
}
