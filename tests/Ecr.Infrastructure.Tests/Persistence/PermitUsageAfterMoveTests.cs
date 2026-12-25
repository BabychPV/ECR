// tests/Ecr.Infrastructure.Tests/Persistence/PermitUsageAfterMoveTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// "Where used" of a permit after a document moved to a new template version "from a month": the permit history has the ids of the
/// new version for every month, while the older months keep table instances of the old one.
/// </summary>
/// <remarks>
/// The state is the one <c>DocumentVersionMigrationStore</c> leaves: April and May on version 1, June on version 2, the row segments
/// on version 2.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class PermitUsageAfterMoveTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int April = 202604;
    private const int May = 202605;
    private const int June = 202606;

    private static readonly DateOnly InApril = new(2026, 4, 10);
    private static readonly DateOnly FirstOfJune = new(2026, 6, 1);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_permit_in_force_only_before_the_move_is_listed_with_its_months()
    {
        var permits = await PermitsAsync(2);
        var world = await MoveAsync([May]);
        await AddSegmentsAsync(world, world.NewColumns[1], null, (InApril, permits.Ids[0]), (FirstOfJune, permits.Ids[1]));

        await AssertUsedInAsync(world, permits.Ids[0], April, May);
        await AssertUsedInAsync(world, permits.Ids[1], June);

        await using var db = world.Builder.CreateContext();
        var store = new PermitStore(db);
        foreach (var (period, expected) in new[] { (April, 1), (May, 1), (June, 0) })
        {
            var filtered = await store.FindUsagesAsync(permits.Ids[0], [world.Old.ProjectId], period, 10, CancellationToken.None);
            Assert.Equal((period, expected), (period, filtered.Usage.DocumentCount));
            Assert.Equal((period, expected), (period, filtered.Usage.HistoryLinkCount));
        }

        var counts = await store.CountUsedInDocumentsAsync(permits.Ids, [world.Old.ProjectId], CancellationToken.None);
        Assert.Equal(1, counts.GetValueOrDefault(permits.Ids[0]));
        Assert.Equal(1, counts.GetValueOrDefault(permits.Ids[1]));
        Assert.Equal(1, (await new RegistryStore(db)
            .FindEntryDocumentsAsync(permits.Ids[0], [world.Old.ProjectId], 10, CancellationToken.None)).Total);
    }

    /// <summary>The type of the permit: no other permit of the type is used, so a missed segment gives a type "not used".</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_type_of_a_permit_in_force_only_before_the_move_is_used()
    {
        var used = await PermitsAsync(1);
        var other = await PermitsAsync(1);
        var world = await MoveAsync([May]);
        await AddSegmentsAsync(world, world.NewColumns[1], null, (InApril, used.Ids[0]), (FirstOfJune, other.Ids[0]));

        await using var db = world.Builder.CreateContext();
        var counts = await new PermitStore(db)
            .CountTypeUsedInDocumentsAsync([used.RegistryId], [world.Old.ProjectId], CancellationToken.None);
        Assert.Equal(1, counts.GetValueOrDefault(used.RegistryId));
    }

    /// <summary>
    /// The split window opened in a month after the move writes the parts of an older month with the ids of the month it was opened in.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_part_of_an_older_month_is_a_use_with_the_ids_of_either_version()
    {
        var permits = await PermitsAsync(2);
        var world = await MoveAsync([May]);
        await using (var db = world.Builder.CreateContext())
        {
            db.CellPermitParts.AddRange(
                Part(world, world.Old.TableDefId, world.Old.ColumnDefIds[1], permits.Ids[0]),
                Part(world, world.NewTableId, world.NewColumns[1], permits.Ids[1]));
            await db.SaveChangesAsync();
        }

        await AssertUsedInAsync(world, permits.Ids[0], May);
        await AssertUsedInAsync(world, permits.Ids[1], May);
    }

    /// <summary>A copy of a sheet has its own rows: the row of the original does not answer for it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_permit_of_a_sheet_copy_is_listed_with_the_months_of_the_copy()
    {
        var permits = await PermitsAsync(2);
        var world = await MoveAsync([May]);
        long copyId;
        await using (var db = world.Builder.CreateContext())
        {
            // The composition of a document is on the new version after the move.
            var newSheetId = await db.TableDefs.Where(t => t.Id == world.NewTableId).Select(t => t.SheetDefId).SingleAsync();
            var original = new DocumentSheet(world.Old.DocumentId, newSheetId);
            db.Set<DocumentSheet>().Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.Set<DocumentSheet>().Add(copy);
            await db.SaveChangesAsync();
            copyId = copy.Id;
        }

        await AddInstanceAsync(world, May, world.Old.TableDefId, copyId);
        await AddSegmentsAsync(world, world.NewColumns[1], copyId, (InApril, permits.Ids[0]), (FirstOfJune, permits.Ids[1]));

        await AssertUsedInAsync(world, permits.Ids[0], May);
        await AssertUsedInAsync(world, permits.Ids[1]);
    }

    /// <summary>Only the same sheet, table and column count: a row with the same key elsewhere, or a table without the column, does not.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Another_table_and_a_column_the_old_version_does_not_have_are_not_a_use()
    {
        var permits = await PermitsAsync(4);
        var world = await MoveAsync([May]);
        int addedColumn;
        await using (var db = world.Builder.CreateContext())
        {
            var added = new ColumnDef(world.NewTableId, EcrCode.Create("ADDED"), Text("Added"), 90, CellDataType.Decimal);
            db.ColumnDefs.Add(added);

            // The row is gone from the table of the segment in both older months and stays in another table of the same sheet.
            var instances = await db.TableInstances
                .Where(t => t.DocumentId == world.Old.DocumentId && t.TableDefId == world.Old.TableDefId).Select(t => t.Id).ToListAsync();
            foreach (var row in await db.TableRows.Where(r => instances.Contains(r.TableInstanceId) && r.RowKeyValue == world.RowKeys[0]).ToListAsync())
            {
                row.SoftDelete(new DateTime(2026, 6, 2, 9, 0, 0, DateTimeKind.Utc));
            }

            var other = new TableDef(
                world.Old.SheetDefId, EcrCode.Create("OTHER"), Text("Other"), 90, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(other);
            await db.SaveChangesAsync();
            addedColumn = added.Id;

            var codes = await db.ColumnDefs.Where(c => c.TableDefId == world.Old.TableDefId).Select(c => c.Code).ToListAsync();
            db.ColumnDefs.AddRange(codes.Select((c, i) => new ColumnDef(other.Id, EcrCode.Create(c), Text(c), i + 1, CellDataType.Decimal)));
            await db.SaveChangesAsync();
            await AddInstanceAsync(world, May, other.Id, null);
        }

        await AddSegmentsAsync(world, world.NewColumns[1], null, (InApril, permits.Ids[0]), (FirstOfJune, permits.Ids[1]));
        await AddSegmentsAsync(world, addedColumn, null, 1, (InApril, permits.Ids[2]), (FirstOfJune, permits.Ids[3]));

        await AssertUsedInAsync(world, permits.Ids[0]);
        await AssertUsedInAsync(world, permits.Ids[2]);
        await AssertUsedInAsync(world, permits.Ids[3], June);
    }

    /// <summary>
    /// The undo of the latest permit asks it: opened in a month after the move, a month divided before the move still holds the permit.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_row_has_the_parts_of_its_months_before_the_move()
    {
        var permits = await PermitsAsync(2);
        var world = await MoveAsync([May]);
        await using var db = world.Builder.CreateContext();
        db.CellPermitParts.Add(Part(world, world.Old.TableDefId, world.Old.ColumnDefIds[1], permits.Ids[0]));
        await db.SaveChangesAsync();
        var store = new PermitHistoryStore(db);

        Task<bool> HasAsync(int tableId, int row, long permitId)
            => store.RowHasPartsOfAsync(world.Old.DocumentId, tableId, null, world.RowKeys[row], permitId, CancellationToken.None);

        Assert.True(await HasAsync(world.Old.TableDefId, 0, permits.Ids[0]));
        Assert.True(await HasAsync(world.NewTableId, 0, permits.Ids[0]));
        Assert.False(await HasAsync(world.NewTableId, 1, permits.Ids[0]));
        Assert.False(await HasAsync(world.NewTableId, 0, permits.Ids[1]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_number_of_commands_does_not_depend_on_documents_months_or_permits()
    {
        var small = await CommandsAsync(documents: 1, olderMonths: [May], permitCount: 1);
        var large = await CommandsAsync(documents: 3, olderMonths: [202601, 202602, 202603, May], permitCount: 4);

        Assert.True(small.List > 0 && small.Counts > 0 && small.Entry > 0, $"{small}");
        output.WriteLine($"small {small}, large {large}");
        Assert.Equal(small, large);
    }

    private async Task<(int List, int Counts, int Entry)> CommandsAsync(int documents, int[] olderMonths, int permitCount)
    {
        var permits = await PermitsAsync(permitCount + 1);
        var projects = new List<int>();
        for (var d = 0; d < documents; d++)
        {
            var world = await MoveAsync(olderMonths, rowCount: permitCount);
            projects.Add(world.Old.ProjectId);
            for (var p = 0; p < permitCount; p++)
            {
                await AddSegmentsAsync(world, world.NewColumns[1], null, p, (new DateOnly(2026, 1, 1), permits.Ids[p]), (FirstOfJune, permits.Ids[^1]));
            }
        }

        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var store = new PermitStore(db);

        var page = await store.FindUsagesAsync(permits.Ids[0], projects, null, 100, CancellationToken.None);
        Assert.Equal(documents, page.Usage.DocumentCount);
        Assert.All(page.ItemPeriods, p => Assert.Equal([.. olderMonths.Append(April).Order()], p!.Order()));
        var list = Take(counter);

        var counts = await store.CountUsedInDocumentsAsync(permits.Ids, projects, CancellationToken.None);
        Assert.All(permits.Ids, id => Assert.Equal(documents, counts[id]));
        Assert.Equal(documents, (await store.CountTypeUsedInDocumentsAsync([permits.RegistryId], projects, CancellationToken.None))[permits.RegistryId]);
        var used = Take(counter);

        Assert.Equal(documents, (await new RegistryStore(db).FindEntryDocumentsAsync(permits.Ids[0], projects, 10, CancellationToken.None)).Total);
        return (list, used, Take(counter));
    }

    private static int Take(DbCommandCounter counter)
    {
        var total = counter.Tally.Snapshot().Total;
        counter.Tally.Reset();
        return total;
    }

    /// <summary>The list, its counters and the months it gives for the read scope.</summary>
    private static async Task AssertUsedInAsync(MovedDocument world, long permitId, params int[] periods)
    {
        await using var db = world.Builder.CreateContext();
        var page = await new PermitStore(db).FindUsagesAsync(permitId, [world.Old.ProjectId], null, 10, CancellationToken.None);
        var listed = page.ItemPeriods.SelectMany(p => p ?? []).Order().ToList();
        Assert.Equal((periods.Length == 0 ? 0 : 1, string.Join(",", periods)), (page.Usage.DocumentCount, string.Join(",", listed)));
        Assert.Equal(periods.Length == 0 ? 0 : 1, page.Usage.HistoryLinkCount);
    }

    private static CellPermitPart Part(MovedDocument world, int tableId, int columnId, long permitId)
        => new(May, world.Old.DocumentId, tableId, null, world.RowKeys[0], columnId, 1, permitId, new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 12), 3m);

    private static Task AddSegmentsAsync(MovedDocument world, int columnId, long? copyId, params (DateOnly From, long Permit)[] segments)
        => AddSegmentsAsync(world, columnId, copyId, 0, segments);

    private static async Task AddSegmentsAsync(
        MovedDocument world, int columnId, long? copyId, int row, params (DateOnly From, long Permit)[] segments)
    {
        await using var db = world.Builder.CreateContext();
        var userId = await db.Users.Select(u => u.Id).FirstAsync();
        db.PermitSegments.AddRange(segments.Select(s => PermitSegment.ForRow(
            world.Old.DocumentId, world.NewTableId, copyId, world.RowKeys[row], columnId, s.From, s.Permit, userId,
            new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc))));
        await db.SaveChangesAsync();
    }

    private async Task AddInstanceAsync(MovedDocument world, int period, int tableId, long? copyId)
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 100);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        var now = new DateTime(2026, 5, 3, 9, 0, 0, DateTimeKind.Utc);
        var key = new PeriodKey(period);
        await using var db = world.Builder.CreateContext();
        db.TableInstances.Add(new TableInstance(key, instanceId, world.Old.DocumentId, tableId, now, copyId));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create(world.RowKeys[0]), 1, now));
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// A document with the first month and <paramref name="olderMonths"/> on version 1 and the last month on version 2 of its template.
    /// </summary>
    private async Task<MovedDocument> MoveAsync(int[] olderMonths, int rowCount = 2, int first = April, int last = June)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var old = await builder.BuildAsync(periodKey: first, columnCount: 2, rowCount: rowCount);
        foreach (var month in olderMonths)
        {
            await builder.AddPeriodInstanceAsync(old, new PeriodKey(month));
        }

        int newTableId;
        List<int> newColumns;
        await using (var db = builder.CreateContext())
        {
            var version = new TemplateVersion(old.TemplateId, "2.0.0", 1, new DateTime(2026, 5, 20, 9, 0, 0, DateTimeKind.Utc));
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            var sheet = new SheetDef(version.Id, EcrCode.Create(old.SheetCode), Text("Sheet"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var tableCode = await db.TableDefs.Where(t => t.Id == old.TableDefId).Select(t => t.Code).SingleAsync();
            var table = new TableDef(
                sheet.Id, EcrCode.Create(tableCode), Text("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            var codes = await db.ColumnDefs.Where(c => c.TableDefId == old.TableDefId).OrderBy(c => c.Ordinal).Select(c => c.Code).ToListAsync();
            var columns = codes.Select((c, i) => new ColumnDef(table.Id, EcrCode.Create(c), Text(c), i + 1, CellDataType.Decimal)).ToList();
            db.ColumnDefs.AddRange(columns);
            await db.SaveChangesAsync();
            newTableId = table.Id;
            newColumns = [.. columns.Select(c => c.Id)];
        }

        var june = await builder.AddPeriodInstanceAsync(old with { TableDefId = newTableId }, new PeriodKey(last));
        return new MovedDocument(builder, old, newTableId, newColumns, june.RowKeys);
    }

    private async Task<(int RegistryId, List<long> Ids)> PermitsAsync(int count)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create($"PRM_MV{tag}"), Text("Permit"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        var user = new User($"prmv_{tag}", $"prmv_{tag}", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var entries = Enumerable.Range(1, count).Select(i => new RegistryEntry(registry.Id, EcrCode.Create($"P{i}"), Text($"P-{i}"))).ToList();
        db.RegistryEntries.AddRange(entries);
        await db.SaveChangesAsync();
        return (registry.Id, [.. entries.Select(e => e.Id)]);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record MovedDocument(
        TestDocumentBuilder Builder, TestDocument Old, int NewTableId, IReadOnlyList<int> NewColumns, IReadOnlyList<string> RowKeys);
}
