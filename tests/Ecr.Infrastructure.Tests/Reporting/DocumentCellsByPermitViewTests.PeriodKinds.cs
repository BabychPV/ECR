using System.Globalization;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F308: the parts of a number in a month column lie under the month of the column, which is no period in a project of years, and another period in one of
/// quarters. They go where the number goes: into the reports of an archived year, into "Where used" and away with the number (rpt.fn_PeriodOfParts).
/// </summary>
/// <remarks>
/// Quarterly: 202603 is the third quarter and also the key of the parts of March, whose number the first quarter keeps. YearLayout: a year sheet of months keeps
/// the number of a column without a month in January, and its parts lie under the month of the row (F05).
/// </remarks>
public sealed partial class DocumentCellsByPermitViewTests
{
    public enum Kind
    {
        /// <summary>March in March.</summary>
        Monthly,

        /// <summary>March in the first quarter.</summary>
        Quarterly,

        /// <summary>March in the only period.</summary>
        Yearly,

        /// <summary>March in the first half of the year.</summary>
        Halves,

        /// <summary>The number of a row of March, kept in January.</summary>
        YearLayout,
    }

    /// <summary>
    /// The transfer takes the periods of the projects: of the parts of a year of quarters or of a whole year the later months stay in the live table. The report
    /// divides the archived number as it did the live one, also while a return has copies in both places.
    /// </summary>
    [Theory]
    [InlineData(Kind.Monthly)]
    [InlineData(Kind.Quarterly)]
    [InlineData(Kind.Yearly)]
    [InlineData(Kind.Halves)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task An_archived_number_is_divided_wherever_its_parts_lie(Kind kind)
    {
        var world = await DividedAsync(kind);
        var live = await DividedRowsAsync(world.Kit);
        Assert.Equal(["1 A 5.5 False", "2 B 6.5 False"], live);
        string[] archived = [.. live.Select(r => r.Replace("False", "True", StringComparison.Ordinal))];
        try
        {
            await CopyToArchiveAsync(world.Kit);
            Assert.Equal(live, await DividedRowsAsync(world.Kit));

            await RemoveNumbersAsync(world.Kit);
            await QueryAsync($"UPDATE arc.CellPermitPart SET Id = -Id WHERE DocumentId = {world.Kit.DocumentId}; SELECT 1;"); // a return gives them new ids
            Assert.Equal(archived, await DividedRowsAsync(world.Kit)); // the parts in both places

            await QueryAsync($"DELETE FROM {(kind == Kind.Monthly ? "doc" : "arc")}.CellPermitPart WHERE DocumentId = {world.Kit.DocumentId}; SELECT 1;");
            Assert.Equal(archived, await DividedRowsAsync(world.Kit));
        }
        finally
        {
            await RemoveArchivedAsync(world.Kit);
        }
    }

    /// <summary>The permit of a part is used in the period that keeps the number, and is named with that period: live, and the same in the archive.</summary>
    [Theory]
    [InlineData(Kind.Monthly)]
    [InlineData(Kind.Quarterly)]
    [InlineData(Kind.Yearly)]
    [InlineData(Kind.Halves)]
    [InlineData(Kind.YearLayout)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task The_permit_of_a_part_is_used_in_the_period_of_the_number(Kind kind)
    {
        var world = await DividedAsync(kind);
        var expected = $"all {world.Period}; {world.Period} {world.Period}; 202603 {(world.Period == 202603 ? "202603" : string.Empty)}; documents 1 1 1";
        Assert.Equal(expected, await UsesAsync(world));
        try
        {
            await CopyToArchiveAsync(world.Kit);
            await RemoveNumbersAsync(world.Kit);
            await QueryAsync(
                $"DELETE FROM {(kind is Kind.Monthly or Kind.YearLayout ? "doc" : "arc")}.CellPermitPart WHERE DocumentId = {world.Kit.DocumentId}; SELECT 1;");
            Assert.Equal(expected, await UsesAsync(world));
        }
        finally
        {
            await RemoveArchivedAsync(world.Kit);
        }
    }

    /// <summary>A number whose formula is gone takes its parts along, and leaves those of another column.</summary>
    [Theory]
    [InlineData(Kind.Monthly)]
    [InlineData(Kind.Quarterly)]
    [InlineData(Kind.Yearly)]
    [InlineData(Kind.Halves)]
    [InlineData(Kind.YearLayout)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task The_parts_go_with_the_number(Kind kind)
    {
        var world = await DividedAsync(kind);
        await PartsAsync(world.Kit, world.Kit.T, "R1", world.Kit.Col["M04"], 202604, (world.OnlyInPart, new(2026, 4, 1), new(2026, 4, 30), 1m));

        await ForgetAsync(world.Period, world.RowId, world.ColumnId);

        await using var db = sql.CreateContext();
        Assert.Equal(
            [world.Kit.Col["M04"]],
            await db.CellPermitParts.Where(p => p.DocumentId == world.Kit.DocumentId).Select(p => p.ColumnDefId).ToListAsync());
    }

    /// <summary>
    /// Every quarter keeps a number of its own in a month column, and they are divided by the same parts: they stay for the quarter that still has its number (it
    /// may be approved), and go with the last one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task The_parts_stay_while_another_quarter_has_a_number_they_divide()
    {
        var world = await DividedAsync(Kind.Quarterly);
        var second = await RowInAsync(world.Kit, 202602);
        await CellAsync(world.Kit.T, second, world.ColumnId, 12m, period: 202602);

        await QueryAsync($"DELETE FROM doc.CellValue WHERE TableRowId = {world.RowId} AND ColumnDefId = {world.ColumnId}; SELECT 1;");
        await ForgetAsync(world.Period, world.RowId, world.ColumnId);
        await using var db = sql.CreateContext();
        Assert.Equal(3, await db.CellPermitParts.CountAsync(p => p.DocumentId == world.Kit.DocumentId));

        await QueryAsync($"DELETE FROM doc.CellValue WHERE TableRowId = {second} AND ColumnDefId = {world.ColumnId}; SELECT 1;");
        await ForgetAsync(202602, second, world.ColumnId);
        Assert.Equal(0, await db.CellPermitParts.CountAsync(p => p.DocumentId == world.Kit.DocumentId));
    }

    private sealed record DividedWorld(Kit Kit, int Period, long RowId, int ColumnId, long OnlyInPart);

    /// <summary>
    /// One row with a number of March, 12, divided between A and B from the 15th; a third part, which the changes of the row do not have, names a permit that is
    /// used nowhere else.
    /// </summary>
    private async Task<DividedWorld> DividedAsync(Kind kind)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var kit = await BuildAsync(tag);
        var (periodKind, months, home) = kind switch
        {
            Kind.Monthly or Kind.YearLayout => (PeriodKind.Monthly, 1, kind == Kind.Monthly ? 202603 : 202601),
            Kind.Quarterly => (PeriodKind.Quarterly, 3, 202601),
            Kind.Halves => (PeriodKind.Custom, 6, 202601),
            _ => (PeriodKind.Yearly, 12, 202601),
        };
        var column = kit.Col[kind == Kind.YearLayout ? "Q" : "M03"];
        long only;
        await using (var db = sql.CreateContext())
        {
            var project = await db.Documents.Where(d => d.Id == kit.DocumentId).Select(d => d.ProjectId).SingleAsync();
            await db.Projects.Where(p => p.Id == project).ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, periodKind));
            await db.Periods.Where(p => p.ProjectId == project).ExecuteDeleteAsync();
            db.Periods.AddRange(Enumerable.Range(1, 12 / months).Select(n => new Period(
                project, new PeriodKey(202600 + n), (byte)n, new DateOnly(2026, ((n - 1) * months) + 1, 1), new DateOnly(2026, 1, 1).AddMonths(n * months).AddDays(-1))));
            var registry = await db.RegistryEntries.Where(e => e.Id == kit.A).Select(e => e.RegistryDefId).SingleAsync();
            var entry = new RegistryEntry(registry, EcrCode.Create($"C{tag}"), Name("C"), 1, Now);
            db.RegistryEntries.Add(entry);
            await db.SaveChangesAsync();
            only = entry.Id;
            if (kind == Kind.YearLayout)
            {
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE v SET Layout = 1 FROM cfg.TemplateVersion AS v JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id
                      JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id WHERE t.Id = {kit.T}
                    """);
            }
        }

        var row = await RowInAsync(kit, home);
        await CellAsync(kit.T, row, kit.Col["PERMIT"], permit: kit.A, period: home);
        await CellAsync(kit.T, row, column, 12m, period: home);
        await SegmentAsync(kit, kit.T, "R1", new DateOnly(2026, 3, 15), kit.B);
        await PartsAsync(
            kit, kit.T, "R1", column, 202603, (kit.A, new(2026, 3, 1), new(2026, 3, 14), 5.5m), (kit.B, new(2026, 3, 15), new(2026, 3, 30), 6.5m),
            (only, new(2026, 3, 31), new(2026, 3, 31), 1m));
        return new DividedWorld(kit, home, row, column, only);
    }

    private async Task<long> RowInAsync(Kit kit, int period)
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await using var db = sql.CreateContext();
        db.TableInstances.Add(new TableInstance(new PeriodKey(period), instance, kit.DocumentId, kit.T, Now));
        db.TableRows.Add(new TableRow(new PeriodKey(period), row, instance, RowKey.Create("R1"), 1, Now));
        await db.SaveChangesAsync();
        return row;
    }

    private async Task<List<string>> DividedRowsAsync(Kit kit)
        => [.. (await QueryAsync(
                $"SELECT PartNo, PermitCode, ValueNumeric, IsArchived FROM rpt.v_DocumentCellsByPermit WHERE DocumentId = {kit.DocumentId} ORDER BY PartNo"))
            .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r[0]} {r[1]} {Convert.ToDecimal(r[2], CultureInfo.InvariantCulture):0.#} {r[3]}"))];

    /// <summary>The live rows go, the parts stay: a transfer empties the partitions of the periods only.</summary>
    private Task<List<object?[]>> RemoveNumbersAsync(Kit kit)
        => QueryAsync($"""
            DELETE c FROM doc.CellValue AS c
             WHERE c.TableRowId IN (SELECT r.Id FROM doc.TableRow AS r WHERE r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId}));
            DELETE FROM doc.TableRow WHERE TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i WHERE i.DocumentId = {kit.DocumentId});
            DELETE FROM doc.TableInstance WHERE DocumentId = {kit.DocumentId};
            SELECT 1;
            """);

    /// <summary>The periods the places of the permit are named with, unfiltered and for two months; the documents by the three counters.</summary>
    private async Task<string> UsesAsync(DividedWorld world)
    {
        await using var db = sql.CreateContext();
        var project = await db.Documents.Where(d => d.Id == world.Kit.DocumentId).Select(d => d.ProjectId).SingleAsync();
        var type = await db.RegistryEntries.Where(e => e.Id == world.OnlyInPart).Select(e => e.RegistryDefId).SingleAsync();
        var store = new PermitStore(db);
        var said = new List<string>();
        foreach (var month in new int?[] { null, world.Period, 202603 })
        {
            var page = await store.FindUsagesAsync(world.OnlyInPart, [project], month, 10, CancellationToken.None);
            Assert.Equal(page.Usage.Items.Select(i => i.PeriodKey!.Value), page.ItemPeriods.SelectMany(p => p!));
            said.Add($"{month?.ToString(CultureInfo.InvariantCulture) ?? "all"} {string.Join(",", page.Usage.Items.Select(i => i.PeriodKey))}");
        }

        var permits = (await store.CountUsedInDocumentsAsync([world.OnlyInPart], [project], CancellationToken.None)).GetValueOrDefault(world.OnlyInPart);
        var types = (await store.CountTypeUsedInDocumentsAsync([type], [project], CancellationToken.None)).GetValueOrDefault(type);
        var documents = (await new RegistryStore(db).FindEntryDocumentsAsync(world.OnlyInPart, [project], 10, CancellationToken.None)).Total;
        return $"{string.Join("; ", said)}; documents {permits} {types} {documents}";
    }

    private async Task ForgetAsync(int period, long row, int column)
    {
        await using var db = sql.CreateContext();
        await DocumentVersionMigrationStore.ForgetPermitPartsAsync(db, period, [new CellAddress(new PeriodKey(period), row, column)], CancellationToken.None);
    }
}
