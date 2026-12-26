using Ecr.Application.Common;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The number "references of all kinds" of a registry counts what uses it now: header fields of templates too, and nothing deleted. The number
/// beside it, "In templates", already counts so (<c>CountTemplateUsageAsync</c>).
/// </summary>
[Collection("SqlServer")]
public sealed class RegistryDefinitionUsageCountTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>The only use of the registry is a field in the header of the document: "0 references" would say that nothing depends on it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_header_field_of_a_template_is_a_reference()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
        await using var db = sql.CreateContext();
        var registry = await RegistryAsync(db);
        var field = new HeaderFieldDef(document.TemplateVersionId, Code("H"), Name("Place"), 1, CellDataType.Lookup);
        field.SetLookup(registry);
        db.HeaderFieldDefs.Add(field);
        await db.SaveChangesAsync();

        var usage = await UsageAsync(db, registry);

        Assert.Equal((1, 1), (await InTemplatesAsync(db, registry), usage.Total));
        Assert.Contains(field.Code, Assert.Single(usage.Items).Label, StringComparison.Ordinal);
    }

    /// <summary>Two columns read the registry; one is deleted, itself or with its table or sheet.</summary>
    [Theory]
    [InlineData("column")]
    [InlineData("table")]
    [InlineData("sheet")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_deleted_column_is_no_reference(string deleted)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var (live, gone) = (await builder.BuildAsync(rowCount: 1), await builder.BuildAsync(rowCount: 1));
        await using var db = sql.CreateContext();
        var registry = await RegistryAsync(db);
        var kept = await ColumnAsync(db, live.TableDefId, registry);
        var column = await ColumnAsync(db, gone.TableDefId, registry);
        Assert.Equal(2, (await UsageAsync(db, registry)).Total);

        switch (deleted)
        {
            case "column":
                column.SoftDelete(1, Now);
                break;
            case "table":
                (await db.TableDefs.SingleAsync(t => t.Id == gone.TableDefId)).SoftDelete(1, Now);
                break;
            default:
                (await db.SheetDefs.SingleAsync(s => s.Id == gone.SheetDefId)).SoftDelete(1, Now);
                break;
        }

        await db.SaveChangesAsync();

        var usage = await UsageAsync(db, registry);

        Assert.Equal((1, 1), (await InTemplatesAsync(db, registry), usage.Total));
        Assert.EndsWith("." + kept.Code, Assert.Single(usage.Items).Label, StringComparison.Ordinal);
    }

    private static Task<UsageResponse> UsageAsync(EcrDbContext db, int registry)
        => new RegistryStore(db).FindDefinitionUsageAsync(registry, UsageResponse.PageSize, CancellationToken.None);

    private static async Task<int> InTemplatesAsync(EcrDbContext db, int registry)
        => (await new RegistryStore(db).CountTemplateUsageAsync(CancellationToken.None)).TryGetValue(registry, out var usage) ? usage.Columns : 0;

    private static async Task<int> RegistryAsync(EcrDbContext db)
    {
        var registry = new RegistryDef(Code("REG"), Name("Places"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        return registry.Id;
    }

    private static async Task<ColumnDef> ColumnAsync(EcrDbContext db, int table, int registry)
    {
        var column = new ColumnDef(table, Code("C"), Name("Place"), 50, CellDataType.Lookup);
        column.SetLookup(registry);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        return column;
    }

    private static EcrCode Code(string prefix) => EcrCode.Create(prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant());

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
