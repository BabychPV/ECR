// tests/Ecr.Infrastructure.Tests/Persistence/VersionCounterpartTwoMovesTests.cs
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F175: the months of a year may stand on the first and on the third version of a template. Each move keeps only its own renames, so a column that
/// was renamed in one of the two moves is found through the version between them.
/// </summary>
[Collection("SqlServer")]
public sealed class VersionCounterpartTwoMovesTests(SqlServerFixture sql)
{
    private const int Key = 202610;
    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <remarks>Mutation: follow one kept pair only - no column in both directions, in all three cases.</remarks>
    /// <param name="first">The first move renamed the column.</param>
    /// <param name="second">The second move renamed it.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F175")]
    public async Task A_column_renamed_in_one_of_two_moves_is_found_in_both_directions(bool first, bool second)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Key, columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var one = (Version: doc.TemplateVersionId, Table: doc.TableDefId, Column: doc.ColumnDefIds[0]);
        var two = await MovedAsync(db, doc, one, first ? "RENAMED1" : null);
        var three = await MovedAsync(db, doc, two, second ? "RENAMED2" : null);

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var metadata = new MetadataCache(memory, db);
        var (oldest, newest) = (await metadata.GetAsync(one.Version, CancellationToken.None), await metadata.GetAsync(three.Version, CancellationToken.None));
        var renames = await new ColumnRenameMap(db).GetAsync(doc.DocumentId, CancellationToken.None);

        var forward = VersionCounterpart.Of(oldest, one.Table, newest, renames);
        var backward = VersionCounterpart.Of(newest, three.Table, oldest, renames);

        Assert.Equal((three.Table, three.Column), (forward!.TableDefId, forward.Columns.GetValueOrDefault(one.Column)));
        Assert.Equal((one.Table, one.Column), (backward!.TableDefId, backward.Columns.GetValueOrDefault(three.Column)));
    }

    /// <summary>
    /// The first move renamed the column, and the second version has a new one under the old code: these are two columns, and the third version tells
    /// them apart as well.
    /// </summary>
    /// <remarks>Mutation: link the columns of one code although a move has renamed the older one - the renamed column leads to the new one.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F175")]
    public async Task A_new_column_under_the_old_code_is_another_column()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Key, columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var one = (Version: doc.TemplateVersionId, Table: doc.TableDefId, Column: doc.ColumnDefIds[0]);
        var code = await db.ColumnDefs.Where(c => c.Id == one.Column).Select(c => c.Code).SingleAsync();
        var two = await MovedAsync(db, doc, one, "RENAMED1");
        db.ColumnDefs.Add(new ColumnDef(
            two.Table, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = "New" }), 50, CellDataType.Decimal));
        await db.SaveChangesAsync();

        var (forward, backward) = await new ColumnRenameMap(db).GetAsync(doc.DocumentId, CancellationToken.None);

        Assert.Equal(two.Column, forward[one.Column]);
        Assert.Equal(one.Column, backward[two.Column]);
        Assert.Single(forward);
        Assert.Single(backward);
    }

    /// <summary>The next version of the template: the same codes and other ids; a renamed column is kept as the move keeps it.</summary>
    private static async Task<(int Version, int Table, int Column)> MovedAsync(
        EcrDbContext db, TestDocument doc, (int Version, int Table, int Column) from, string? newCode)
    {
        var version = await new TemplateVersionStore(db).CloneAsync(
            from.Version, FormattableString.Invariant($"8.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, Now, CancellationToken.None);
        var code = await db.ColumnDefs.Where(c => c.Id == from.Column).Select(c => c.Code).SingleAsync();
        var column = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.Code == code && db.TableDefs.Any(t => t.Id == c.TableDefId && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version)))
            .Select(c => new { c.Id, c.TableDefId })
            .SingleAsync();
        if (newCode is not null)
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET Code = {newCode} WHERE Id = {column.Id}"));
            db.ColumnRenames.Add(new ColumnRename(from.Column, column.Id));
            db.ColumnRenameProjects.Add(new ColumnRenameProject(from.Column, column.Id, doc.ProjectId));
            await db.SaveChangesAsync();
        }

        return (version, column.TableDefId, column.Id);
    }
}
