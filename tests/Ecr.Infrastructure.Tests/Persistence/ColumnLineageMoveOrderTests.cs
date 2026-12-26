// tests/Ecr.Infrastructure.Tests/Persistence/ColumnLineageMoveOrderTests.cs
using System.Globalization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F183: a project may move to an older version as well, and a code that was given up may be given to another column. What the former ids of a column
/// are is decided by the renames of the moves and not by the order of the versions.
/// </summary>
/// <remarks>
/// The versions are written as the codes of their columns, separated by <c>|</c>; <c>2B</c> is the column B of the second version, <c>1A&gt;2B</c> a
/// kept rename. The same cases hold for tables.
/// </remarks>
[Collection("SqlServer")]
public sealed class ColumnLineageMoveOrderTests(SqlServerFixture sql)
{
    private static readonly string[] OfTwoProjects = ["1A", "2B", "2C"];

    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The project was on version 2 without a rename, went back, and then on to version 3 or 4.</summary>
    [Theory]
    [InlineData("A|A|B", "1A>3B", "3B", "1A,2A,3B")]
    [InlineData("A|A|A|B", "2A>4B", "4B", "1A,2A,3A,4B")]
    [InlineData("A|B|C", "1A>2B,2B>3C", "3C", "1A,2B,3C")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public Task A_version_between_the_two_of_a_rename_is_not_lost(string versions, string renames, string asked, string expected)
        => HoldsAsync(versions, renames, asked, expected);

    /// <summary>
    /// A takes the code of a dropped B; a move back from a version that has a new A; a swap and the swap back; and the new column itself.
    /// </summary>
    [Theory]
    [InlineData("AB|B", "1A>2B", "2B", "1A,2B")]
    [InlineData("A|BA", "2B>1A", "1A", "1A,2B")]
    [InlineData("AB|AB", "1A>2B,1B>2A,2B>1A,2A>1B", "1A", "1A,2B")]
    [InlineData("A|BA", "1A>2B", "2A", "2A")]
    [InlineData("A|B|BA", "1A>2B", "3B", "1A,2B,3B")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public Task Another_column_under_a_former_code_is_not_this_one(string versions, string renames, string asked, string expected)
        => HoldsAsync(versions, renames, asked, expected);

    /// <summary>Two projects on one template moved between the same versions with different renames: neither sees those of the other.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task Two_projects_with_different_moves_do_not_influence_each_other()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var first = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        var second = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var world = await ArrangeAsync(db, first, "A|BC", "1A>2B", tables: false);
        await RenamedAsync(db, world, "1A>2C", second.ProjectId);

        var ofFirst = await new ColumnPathMapper(db).LineageAsync([world["1A"], world["2B"], world["2C"]], first.DocumentId, CancellationToken.None);
        var ofSecond = await new ColumnPathMapper(db).LineageAsync([world["1A"], world["2B"], world["2C"]], second.DocumentId, CancellationToken.None);

        Assert.Equal(["1A,2B", "1A,2B", "2C"], OfTwoProjects.Select(c => Text(world, ofFirst[world[c]])));
        Assert.Equal(["1A,2C", "2B", "1A,2C"], OfTwoProjects.Select(c => Text(world, ofSecond[world[c]])));
    }

    /// <summary>
    /// The project was on version 3, renamed A to B when it moved to version 2, and went on to version 1 without a rename. The renames leave a doubt between
    /// the two columns of version 1; then the code decides where the source writes.
    /// </summary>
    /// <remarks>Mutation: take the only linked column without asking whether another one is doubtful - the number goes into 1A.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task In_doubt_a_mapping_goes_by_the_code()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var world = await ArrangeAsync(db, doc, "AB|B|AC|BC", "3A>2B", tables: false);
        var expected = world["1B"];
        var table = await db.ColumnDefs.Where(c => c.Id == expected).Select(c => c.TableDefId).SingleAsync();

        var mapped = await new MappingTargetResolver(db).MapColumnsAsync([world["2B"]], table, doc.DocumentId, CancellationToken.None);

        Assert.Equal(expected, Assert.Single(mapped).Value.ColumnDefId);
    }

    private async Task HoldsAsync(string versions, string renames, string asked, string expected)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var mapper = new ColumnPathMapper(db);

        var columns = await ArrangeAsync(db, doc, versions, renames, tables: false);
        var ofColumn = await mapper.LineageAsync([columns[asked]], doc.DocumentId, CancellationToken.None);
        var tables = await ArrangeAsync(db, doc, versions, renames, tables: true);
        var ofTable = await mapper.TableLineageAsync([tables[asked]], doc.DocumentId, CancellationToken.None);

        Assert.Equal((expected, expected), (Text(columns, ofColumn[columns[asked]]), Text(tables, ofTable[tables[asked]])));
    }

    private static string Text(Dictionary<string, int> world, IEnumerable<int> ids)
        => string.Join(",", ids.Select(id => world.SingleOrDefault(p => p.Value == id).Key ?? "?").Order(StringComparer.Ordinal));

    /// <summary>The versions on a sheet of their own; the ids by <c>2B</c>.</summary>
    private static async Task<Dictionary<string, int>> ArrangeAsync(
        EcrDbContext db, TestDocument doc, string versions, string renames, bool tables)
    {
        var world = new Dictionary<string, int>(StringComparer.Ordinal);
        var columnOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var number = 0;
        foreach (var codes in versions.Split('|'))
        {
            number++;
            var version = new TemplateVersion(
                doc.TemplateId, FormattableString.Invariant($"9.{(tables ? 2 : 1)}.{number}.1"), 1, Now, doc.TemplateVersionId);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            var sheet = new SheetDef(version.Id, EcrCode.Create(tables ? "LINT" : "LINC"), Name("Sheet"), 7);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            TableDef? table = null;
            var order = 0;
            foreach (var code in codes.Select(c => c.ToString()))
            {
                order++;
                if (tables || table is null)
                {
                    table = new TableDef(
                        sheet.Id, EcrCode.Create(tables ? $"T{code}" : "TBL"), Name("Table"), order, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
                    db.TableDefs.Add(table);
                    await db.SaveChangesAsync();
                }

                var column = new ColumnDef(table.Id, EcrCode.Create(tables ? "K" : $"C{code}"), Name("Column"), order, CellDataType.Decimal);
                db.ColumnDefs.Add(column);
                await db.SaveChangesAsync();
                var key = number.ToString(CultureInfo.InvariantCulture) + code;
                columnOf[key] = column.Id;
                world[key] = tables ? table.Id : column.Id;
            }
        }

        await RenamedAsync(db, columnOf, renames, doc.ProjectId);
        return world;
    }

    private static async Task RenamedAsync(EcrDbContext db, Dictionary<string, int> columns, string renames, int projectId)
    {
        foreach (var pair in renames.Split(',').Select(r => r.Split('>')))
        {
            db.ColumnRenames.Add(new ColumnRename(columns[pair[0]], columns[pair[1]]));
            db.ColumnRenameProjects.Add(new ColumnRenameProject(columns[pair[0]], columns[pair[1]], projectId));
        }

        await db.SaveChangesAsync();
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
