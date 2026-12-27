// tests/Ecr.Api.Tests/TemplatePackageImportApiTests.RowUnits.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F82: the unit of a template row goes into the package by its code and comes back with the import.</summary>
public sealed partial class TemplatePackageImportApiTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F82")]
    public async Task The_unit_of_a_row_survives_the_export_and_the_import()
    {
        const string key = "METHANE";
        var seeded = await SeedAsync().ConfigureAwait(true);
        await using var db = Context();
        var unit = await db.Units.Where(u => u.Code == "pct_vol").Select(u => u.Id).SingleAsync().ConfigureAwait(true);
        var tableId = await (from t in db.TableDefs
                             join s in db.SheetDefs on t.SheetDefId equals s.Id
                             where s.TemplateVersionId == seeded.VersionId
                             select t.Id).SingleAsync().ConfigureAwait(true);
        var row = new RowDef(tableId, RowKey.Create(key), 1, Name("Methane"), RowKind.Item);
        row.SetUnit(unit);
        db.RowDefs.Add(row);
        await db.SaveChangesAsync().ConfigureAwait(true);
        (await db.TemplateVersions.SingleAsync(v => v.Id == seeded.VersionId).ConfigureAwait(true)).Publish(1, Now);
        await db.SaveChangesAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, All).ConfigureAwait(true);
        var package = await ExportAsync(client, seeded.VersionId).ConfigureAwait(true);
        var exported = package["templateVersion"]!["sheets"]!.AsArray()
            .SelectMany(s => s!["tables"]!.AsArray())
            .SelectMany(t => t!["rows"]!.AsArray())
            .Single(r => r!["rowKey"]!.GetValue<string>() == key)!;
        Assert.Equal("pct_vol", exported["unit"]!.GetValue<string>());

        var created = await ApplyAsync(client, package).ConfigureAwait(true);
        var versionId = created.GetProperty("templateVersionId").GetInt32();

        var imported = await (from r in db.RowDefs.AsNoTracking()
                              join t in db.TableDefs on r.TableDefId equals t.Id
                              join s in db.SheetDefs on t.SheetDefId equals s.Id
                              where s.TemplateVersionId == versionId && r.RowKeyValue == key
                              select r.UnitId).SingleAsync().ConfigureAwait(true);
        Assert.Equal(unit, imported);
        Assert.True(await db.TemplateVersions.Where(v => v.Id == versionId).Select(v => v.EnforcesUnitLimits).SingleAsync().ConfigureAwait(true));
    }
}
