// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.StillMissing.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-missing-marks (F39): changes of the approved month itself that nobody tells it about. Every case has its control: with the month open the
/// same change gives the new number, so the approved one would be another number today.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string StillMissing = "fx-missing-marks";

    /// <summary>A table with one row per month of <c>RowMonths</c>, or one row, in every month of the document.</summary>
    private sealed record AddedTable(int TableDefId, int SheetDefId, string Code, IReadOnlyDictionary<string, int> Columns, IReadOnlyDictionary<int, long[]> Rows);

    /// <summary>
    /// Another sheet calculates its number of February, the approved sheet adds these numbers up in February. A new version of the methodology
    /// of the other sheet changes its number: no value was typed, and no other month reads it.
    /// </summary>
    [Theory]
    [InlineData(TemplateLayout.PerMonthCopies, false)]
    [InlineData(TemplateLayout.PerMonthCopies, true)]
    [InlineData(TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", StillMissing)]
    public async Task A_number_of_another_sheet_changed_by_a_new_version_is_new_or_out_of_date(TemplateLayout layout, bool approved)
    {
        var world = await ArrangeEmptyAsync(layout);
        var other = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], Code("V", 2), Code("Q", 2));
        var source = await PublishOnAsync(
            world, other.TableDefId, other.Columns[Code("Q", 2)], "Q02", $"rows from {other.Code};\noutput Q02: kg = row.V[period.Month] * 2;");
        var reader = await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, "ZRES"), "Z",
            $"rows from {world.TableCode};\ntable Src = {other.Code};\noutput Z: kg = Sum(Src.Q[period.Month]);");
        await DependAsync(world, reader, source);
        await SetCellAsync(world, other, month: 2, row: 0, Code("V", 2), 10m);
        await RunMonthAsync(world, 2, minutes: 0);
        Assert.Equal("Z|20", await ReaderValueAsync(world, 2));
        if (approved)
        {
            await ApproveAsync(world, 2);
        }

        await PublishVersionAsync(world, source, "Q02", $"rows from {other.Code};\noutput Q02: kg = row.V[period.Month] * 6;");
        await RunMonthAsync(world, 2, minutes: 10);

        await NewOrOutOfDateAsync(world, "Z", 2);
    }

    /// <summary>
    /// A year table with its months in rows, on the approved sheet itself. January is approved and locks its own row only; the row of March is
    /// open and typed in. The table is kept in January, and a methodology of January adds up all its rows.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", StillMissing)]
    public async Task A_row_of_a_later_month_on_the_same_sheet_makes_a_new_number_or_a_mark(bool approved)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var months = await AddTableAsync(world, TableLayoutKind.PerPeriodInstance, ownSheet: true, [1, 3], "V");
        await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, "ZRES"), "Z",
            $"rows from {world.TableCode};\ntable Src = {months.Code};\noutput Z: kg = Sum(Src.V) * 2;");
        await SetCellAsync(world, months, month: 1, row: 0, "V", 4m);
        await SetCellAsync(world, months, month: 1, row: 1, "V", 6m);
        await RunMonthAsync(world, 1, minutes: 0);
        Assert.Equal("Z|20", await ReaderValueAsync(world, 1));
        if (approved)
        {
            await ApproveAsync(world, 1);
        }

        await SetCellAsync(world, months, month: 1, row: 1, "V", 26m);
        await JournalOfAsync(world, months, month: 1, row: 1, "V", "6", "26", minutes: 1);
        await RunMonthAsync(world, 1, minutes: 10);

        await NewOrOutOfDateAsync(world, "Z", 1);
    }

    /// <summary>
    /// A common column of a year has no later month: its value is kept once, in January. On another sheet it marks every approved month that reads
    /// it; on the approved sheet itself it is locked (DependentMonthsApiTests.Approved_month_blocks_a_shared_value_that_nothing_reads).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", StillMissing)]
    public async Task A_common_column_of_another_sheet_marks_every_approved_month_that_reads_it()
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        var other = await AddTableAsync(world, TableLayoutKind.MonthsInColumns, ownSheet: false, [], "V");
        await PublishOnAsync(
            world, world.Doc.TableDefId, await ColumnIdAsync(world, "ZRES"), "Z",
            $"rows from {world.TableCode};\ntable Src = {other.Code};\noutput Z: kg = Sum(Src.V);");
        await ApproveAsync(world, 1);
        await ApproveAsync(world, 3);
        Assert.Empty(await MarkedAsync(world));

        await JournalOfAsync(world, other, month: 1, row: 0, "V", "10", "30", minutes: 1);

        Assert.Equal([Period(1), Period(3)], await MarkedAsync(world));
    }

    // ── steps ────────────────────────────────────────────────────────────

    /// <summary>The world of the class without its two scripts.</summary>
    private async Task<World> ArrangeEmptyAsync(TemplateLayout layout)
    {
        var world = await ArrangeAsync(layout: layout);
        await using var db = world.Builder.CreateContext();
        await db.CalculationBindings.Where(b => b.TableDefId == world.Doc.TableDefId).ExecuteDeleteAsync();
        return world;
    }

    private async Task RunMonthAsync(World world, int month, int minutes)
    {
        await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(minutes));
        await harness.RefreshRegistryAsync();
        await harness.RunAsync(world, periodKey: Period(month));
        await harness.RunPassesAsync(world);
    }

    private static async Task<int> ColumnIdAsync(World world, string code)
    {
        await using var db = world.Builder.CreateContext();
        return (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == world.Doc.TableDefId).ToListAsync()).Single(c => c.Code == code).Id;
    }

    /// <summary>A code that ends with a month is a column of that month; one that begins with Q is calculated.</summary>
    private static async Task<AddedTable> AddTableAsync(World world, TableLayoutKind kind, bool ownSheet, byte[] rowMonths, params string[] columns)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = world.Builder.CreateContext();
        var sheetDefId = world.Doc.SheetDefId;
        if (!ownSheet)
        {
            var sheet = new SheetDef(world.Doc.TemplateVersionId, EcrCode.Create("SHT" + tag), Name("Other"), 2);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            sheetDefId = sheet.Id;
        }

        var table = new TableDef(sheetDefId, EcrCode.Create("TBT" + tag), Name("Added"), 2, kind, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var defs = columns
            .Select((code, i) =>
            {
                var column = new ColumnDef(
                    table.Id, EcrCode.Create(code), Name(code), i + 1,
                    code.StartsWith('Q') ? CellDataType.Calculated : CellDataType.Decimal);
                if (code.Contains("_M", StringComparison.Ordinal))
                {
                    column.SetMonth(true, byte.Parse(code[^2..], System.Globalization.CultureInfo.InvariantCulture));
                }

                return column;
            })
            .ToList();
        db.ColumnDefs.AddRange(defs);
        var rowDefs = Enumerable.Range(0, Math.Max(1, rowMonths.Length))
            .Select(i => new RowDef(table.Id, RowKey.Create($"R{i}{tag}"), i + 1, Name("row"), RowKind.Item))
            .ToList();
        for (var i = 0; i < rowMonths.Length; i++)
        {
            rowDefs[i].SetMonthNumber(rowMonths[i]);
        }

        db.RowDefs.AddRange(rowDefs);
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var rows = new Dictionary<int, long[]>();
        foreach (var month in world.Instances.Keys)
        {
            var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(Key(month), instance, world.Doc.DocumentId, table.Id, Now));
            var first = await loader.ReserveIdsAsync("doc.TableRowSeq", rowDefs.Count, CancellationToken.None);
            rows[month] = [.. rowDefs.Select((_, i) => first + i)];
            db.TableRows.AddRange(rowDefs.Select((row, i) => new TableRow(
                Key(month), first + i, instance, RowKey.Create(row.RowKeyValue), i + 1, Now, row.Id)));
        }

        await db.SaveChangesAsync();
        return new AddedTable(table.Id, sheetDefId, table.Code, defs.ToDictionary(c => c.Code, c => c.Id), rows);
    }

    /// <summary>Publishes a script bound to a column, with what it reads recorded as publication does.</summary>
    private static async Task<int> PublishOnAsync(World world, int tableDefId, int columnId, string output, string text)
    {
        int unitId;
        await using (var db = world.Builder.CreateContext())
        {
            unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        }

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var (methodologyId, versionId) = await PublishAsync(
            world.Builder, world.Doc with { TableDefId = tableDefId }, unitId, output + tag, text, output, columnId);
        await RecordReadsAsync(world, versionId, Compile(text, library: null));
        return methodologyId;
    }

    private static async Task SetCellAsync(World world, AddedTable table, int month, int row, string column, decimal value)
    {
        await using var db = world.Builder.CreateContext();
        var (rowId, columnId) = (table.Rows[month][row], table.Columns[column]);
        var cell = await db.CellValues.SingleOrDefaultAsync(c =>
            c.PeriodKeyValue == Period(month) && c.TableRowId == rowId && c.ColumnDefId == columnId);
        if (cell is null)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(Key(month), rowId, columnId), table.TableDefId, new CellValueData { ValueNumeric = value }));
        }
        else
        {
            cell.Apply(new CellValueData { ValueNumeric = value });
        }

        await db.SaveChangesAsync();
    }

    private static async Task JournalOfAsync(World world, AddedTable table, int month, int row, string column, string before, string after, int minutes)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
             VALUES ({Now.AddMinutes(minutes)}, {Period(month)}, {world.Doc.DocumentId}, {table.Rows[month][row]}, N'r', {table.Columns[column]},
                     {before}, {after}, 7, N'UserEdit')
             """);
    }
}
