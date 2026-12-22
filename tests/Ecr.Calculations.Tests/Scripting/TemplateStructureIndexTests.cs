using System.Runtime.CompilerServices;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// The per-version index answers exactly what the searches it replaced answered: same tables, same columns, same order, on two template
/// shapes with deleted and repeated codes. It belongs to one snapshot and disappears with it.
/// </summary>
public sealed class TemplateStructureIndexTests
{
    private static readonly DateTime Moment = new(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // The searches as they were before the index.
    private static List<ColumnDef> OldColumns(TemplateVersionSnapshot s, int table)
        => [.. s.ColumnsById.Values.Where(c => c.TableDefId == table)];

    private static TableDef? OldTable(TemplateVersionSnapshot s, int table)
        => s.Sheets.SelectMany(x => x.Tables).FirstOrDefault(t => t.Id == table);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Index_answers_the_same_as_the_full_search(bool yearShape)
    {
        var snapshot = Snapshot(yearShape);
        var index = TemplateStructureIndex.For(snapshot);

        foreach (var table in new[] { 11, 12, 13, 14, 999 })
        {
            Assert.Same(OldTable(snapshot, table), index.Table(table));
            Assert.Equal(OldTable(snapshot, table)?.Code ?? string.Empty, ScriptRuntime.TableCodeOf(snapshot, table));
            Assert.Equal(OldColumns(snapshot, table), index.Columns(table), ReferenceEqualityComparer.Instance);
        }

        // Not vacuous: a deleted column, a deleted table, the same code twice in a table and codes that differ only in case are there.
        Assert.Contains(index.Columns(11), c => c.IsDeleted);
        Assert.True(index.Table(13)!.IsDeleted);
        Assert.Equal(2, index.Columns(11).Count(c => c.Code == "Qty"));
        Assert.Contains(index.Columns(12), c => c.Code == "QTY");
        Assert.Empty(index.Columns(999));
        Assert.Null(index.Table(999));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Another_snapshot_of_the_same_version_has_its_own_index()
    {
        var first = Snapshot(yearShape: false);
        var second = first with { Sheets = [], ColumnsById = new Dictionary<int, ColumnDef>() };

        Assert.NotNull(TemplateStructureIndex.For(first).Table(11));
        Assert.Null(TemplateStructureIndex.For(second).Table(11));
        Assert.Empty(TemplateStructureIndex.For(second).Columns(11));
        Assert.Same(TemplateStructureIndex.For(first), TemplateStructureIndex.For(first));
        Assert.NotSame(TemplateStructureIndex.For(first), TemplateStructureIndex.For(second));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Index_disappears_together_with_its_snapshot()
    {
        var (snapshot, index) = UseAndDrop();

        for (var i = 0; i < 10 && (snapshot.IsAlive || index.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(snapshot.IsAlive, "The index must not keep the snapshot alive.");
        Assert.False(index.IsAlive, "The index must not outlive the snapshot.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Snapshot, WeakReference Index) UseAndDrop()
    {
        var snapshot = Snapshot(yearShape: true);
        var index = TemplateStructureIndex.For(snapshot);
        Assert.NotNull(index.Table(11));
        Assert.NotEmpty(index.Columns(11));
        return (new WeakReference(snapshot), new WeakReference(index));
    }

    private static TemplateVersionSnapshot Snapshot(bool yearShape)
    {
        var layout = yearShape ? TableLayoutKind.MonthsInColumns : TableLayoutKind.PerPeriodInstance;
        var sheets = new List<SheetDef> { Sheet(1, "S1"), Sheet(2, "S2") };
        var columns = new Dictionary<int, ColumnDef>();
        var nextId = 500;

        TableDef Table(int id, string code, SheetDef sheet)
        {
            var table = new TableDef(sheet.Id, EcrCode.Create(code), Text(code), id, layout, TableRowMode.Dynamic);
            SetId(table, id);
            sheet.AddTable(table);
            return table;
        }

        ColumnDef Column(int table, string code, CellDataType type = CellDataType.Decimal, byte? month = null)
        {
            var column = new ColumnDef(table, EcrCode.Create(code), Text(code), columns.Count + 1, type);
            SetId(column, nextId--); // the order of the map, not of the ids, is what callers see
            if (month is { } number)
            {
                column.SetMonth(true, number);
            }

            columns[column.Id] = column;
            return column;
        }

        Table(11, "Main", sheets[0]);
        Table(12, "Other", sheets[1]);
        Table(13, "Gone", sheets[1]).SoftDelete(1, Moment);
        Table(14, "NoColumns", sheets[0]);

        Column(11, "Qty").SoftDelete(1, Moment);
        Column(12, "QTY");
        Column(11, "Qty");
        Column(13, "Qty");
        Column(11, "Result", CellDataType.Calculated);
        for (byte month = 1; yearShape && month <= 12; month++)
        {
            Column(11, $"Hours_M{month:00}", month: month);
            Column(12, $"Hours_M{month:00}", month: month);
        }

        return new TemplateVersionSnapshot(7, 1, sheets, columns, new Dictionary<(int, string), RowDef>());
    }

    private static SheetDef Sheet(int id, string code)
    {
        var sheet = new SheetDef(7, EcrCode.Create(code), Text(code), id);
        SetId(sheet, id);
        return sheet;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static void SetId<T>(T entity, int id)
        where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
}
