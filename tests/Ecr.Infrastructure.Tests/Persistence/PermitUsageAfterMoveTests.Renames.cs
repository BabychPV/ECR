// tests/Ecr.Infrastructure.Tests/Persistence/PermitUsageAfterMoveTests.Renames.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class PermitUsageAfterMoveTests
{
    /// <summary>What the move renamed.</summary>
    public enum Renamed
    {
        Column,
        Table,

        /// <summary>The column in two moves, through a version between them.</summary>
        ColumnTwice,
    }

    /// <summary>A move that renames the column or the table keeps the pairs of columns in <c>cfg.ColumnRename</c>, with the project.</summary>
    [Theory]
    [InlineData(Renamed.Column)]
    [InlineData(Renamed.Table)]
    [InlineData(Renamed.ColumnTwice)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_column_or_a_table_renamed_by_the_move_keeps_its_older_months(Renamed renamed)
    {
        var permits = await PermitsAsync(2);
        var world = await MoveAsync([May]);
        await RenameAsync(world, renamed);
        await AddSegmentsAsync(world, world.NewColumns[1], null, (InApril, permits.Ids[0]), (FirstOfJune, permits.Ids[1]));

        await AssertUsedInAsync(world, permits.Ids[0], April, May);
        await AssertUsedInAsync(world, permits.Ids[1], June);
    }

    /// <summary>The undo asks it from a month after the move: a month divided before the move is on the table with the old name.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_row_of_a_table_renamed_by_the_move_has_the_parts_of_its_older_months()
    {
        var permits = await PermitsAsync(2);
        var world = await MoveAsync([May]);
        await RenameAsync(world, Renamed.Table);
        await using var db = world.Builder.CreateContext();
        db.CellPermitParts.Add(Part(world, world.Old.TableDefId, world.Old.ColumnDefIds[1], permits.Ids[0]));
        await db.SaveChangesAsync();
        var store = new PermitHistoryStore(db);

        Task<bool> HasAsync(int row, long permitId)
            => store.RowHasPartsOfAsync(world.Old.DocumentId, world.NewTableId, null, world.RowKeys[row], permitId, CancellationToken.None);

        Assert.True(await HasAsync(0, permits.Ids[0]));
        Assert.False(await HasAsync(1, permits.Ids[0]));
        Assert.False(await HasAsync(0, permits.Ids[1]));
    }

    /// <summary>The new version gets other codes, and the pairs of columns are kept as the move keeps them.</summary>
    private static async Task RenameAsync(MovedDocument world, Renamed renamed)
    {
        await using var db = world.Builder.CreateContext();
        if (renamed == Renamed.Table)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET Code = 'NEW_' + Code WHERE Id = {world.NewTableId}");
        }
        else
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET Code = 'NEW_' + Code WHERE TableDefId = {world.NewTableId}");
        }

        IReadOnlyList<int> before = world.Old.ColumnDefIds;
        if (renamed == Renamed.ColumnTwice)
        {
            var version = new TemplateVersion(world.Old.TemplateId, "1.5.0", 1, new DateTime(2026, 5, 10, 9, 0, 0, DateTimeKind.Utc));
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            var sheet = new SheetDef(version.Id, EcrCode.Create(world.Old.SheetCode), Text("Sheet"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var tableCode = await db.TableDefs.Where(t => t.Id == world.Old.TableDefId).Select(t => t.Code).SingleAsync();
            var table = new TableDef(
                sheet.Id, EcrCode.Create(tableCode), Text("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            var between = before.Select((_, i) => new ColumnDef(table.Id, EcrCode.Create($"BETWEEN{i}"), Text("Column"), i + 1, CellDataType.Decimal)).ToList();
            db.ColumnDefs.AddRange(between);
            await db.SaveChangesAsync();
            AddPairs(before, [.. between.Select(c => c.Id)]);
            before = [.. between.Select(c => c.Id)];
        }

        AddPairs(before, world.NewColumns);
        await db.SaveChangesAsync();

        void AddPairs(IReadOnlyList<int> from, IReadOnlyList<int> to)
        {
            db.ColumnRenames.AddRange(from.Select((id, i) => new ColumnRename(id, to[i])));
            db.ColumnRenameProjects.AddRange(from.Select((id, i) => new ColumnRenameProject(id, to[i], world.Old.ProjectId)));
        }
    }
}
