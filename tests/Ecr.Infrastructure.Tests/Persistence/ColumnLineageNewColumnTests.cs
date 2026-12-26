// tests/Ecr.Infrastructure.Tests/Persistence/ColumnLineageNewColumnTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Version 2 renames A to B; version 3 keeps B and adds a NEW column A; version 4 is as version 3. The former ids of B are those of A up to version 1:
/// the history of B shows no entry of the new column.
/// </summary>
[Collection("SqlServer")]
public sealed class ColumnLineageNewColumnTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <remarks>Mutation: the path of the source of a rename counts in all versions - the new A of versions 3 and 4 is among the ids of B.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F175-rest")]
    public async Task The_former_ids_of_a_renamed_column_have_no_new_column_under_its_old_code()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var (a1, table) = (doc.ColumnDefIds[0], doc.TableDefId);
        var code = await db.ColumnDefs.Where(c => c.Id == a1).Select(c => c.Code).SingleAsync();
        var tableCode = await db.TableDefs.Where(t => t.Id == table).Select(t => t.Code).SingleAsync();

        var two = await CloneAsync(db, doc.TemplateVersionId);
        var b2 = await ColumnAsync(db, two, tableCode, code);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET Code = N'RENAMED' WHERE Id = {b2}");
        db.ColumnRenames.Add(new ColumnRename(a1, b2));
        db.ColumnRenameProjects.Add(new ColumnRenameProject(a1, b2, doc.ProjectId));
        await db.SaveChangesAsync();

        var three = await CloneAsync(db, two);
        var b3 = await ColumnAsync(db, three, tableCode, "RENAMED");
        var tableOfThree = await db.ColumnDefs.Where(c => c.Id == b3).Select(c => c.TableDefId).SingleAsync();
        db.ColumnDefs.Add(new ColumnDef(tableOfThree, EcrCode.Create(code), Name("New"), 50, CellDataType.Decimal));
        await db.SaveChangesAsync();
        var four = await CloneAsync(db, three);
        var b4 = await ColumnAsync(db, four, tableCode, "RENAMED");

        var lineage = await new ColumnPathMapper(db).LineageAsync([b3, b4], doc.DocumentId, CancellationToken.None);

        Assert.Equal([a1, b2, b3, b4], lineage[b3]);
        Assert.Equal([a1, b2, b3, b4], lineage[b4]);
    }

    /// <summary>The same for a table whose code the move changed: a new table under the old code is not one of its former ids.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F175-rest")]
    public async Task The_former_ids_of_a_renamed_table_have_no_new_table_under_its_old_code()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var column = doc.ColumnDefIds[0];
        var code = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.Code).SingleAsync();
        var tableCode = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();

        var two = await CloneAsync(db, doc.TemplateVersionId);
        var columnOfTwo = await ColumnAsync(db, two, tableCode, code);
        var tableOfTwo = await db.ColumnDefs.Where(c => c.Id == columnOfTwo).Select(c => c.TableDefId).SingleAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET Code = N'RENAMEDT' WHERE Id = {tableOfTwo}");
        db.ColumnRenames.Add(new ColumnRename(column, columnOfTwo));
        db.ColumnRenameProjects.Add(new ColumnRenameProject(column, columnOfTwo, doc.ProjectId));
        await db.SaveChangesAsync();

        var three = await CloneAsync(db, two);
        var columnOfThree = await ColumnAsync(db, three, "RENAMEDT", code);
        var tableOfThree = await db.ColumnDefs.Where(c => c.Id == columnOfThree).Select(c => c.TableDefId).SingleAsync();
        var sheet = await db.TableDefs.Where(t => t.Id == tableOfThree).Select(t => t.SheetDefId).SingleAsync();
        db.TableDefs.Add(new TableDef(sheet, EcrCode.Create(tableCode), Name("New"), 9, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed));
        await db.SaveChangesAsync();

        var lineage = await new ColumnPathMapper(db).TableLineageAsync([tableOfThree], doc.DocumentId, CancellationToken.None);

        Assert.Equal([doc.TableDefId, tableOfTwo, tableOfThree], lineage[tableOfThree]);
    }

    private static Task<int> CloneAsync(EcrDbContext db, int from)
        => new TemplateVersionStore(db).CloneAsync(
            from, FormattableString.Invariant($"8.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, Now, CancellationToken.None);

    private static Task<int> ColumnAsync(EcrDbContext db, int version, string tableCode, string code)
        => (from c in db.ColumnDefs.AsNoTracking()
            join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
            join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
            where s.TemplateVersionId == version && t.Code == tableCode && c.Code == code
            select c.Id).SingleAsync();

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
