using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// How a methodology binding finds columns in a template with awkward codes: the same code twice in a table (different case), a deleted
/// column that still has cells, a cell of a column the version does not have, and a copy of the sheet. The expected values are named, so
/// the test holds for the code before the per-version index and after it.
/// </summary>
public sealed class BindingColumnResolutionTests
{
    private const string Script =
        "rows from T1 where row.State == 'on';\ntable G = T2;\noutput S: kg = Sum(G.V where G.K == row.K);\nvar own = row.C?;";

    private const int LiveSource = 71;
    private const int UpperCaseSource = 72;
    private const int DeletedSource = 73;
    private const long OriginalId = 500;
    private const long OriginalOther = 501;
    private const long CopyId = 502;
    private const long CopyOther = 503;

    private static ScriptStand Stand(bool yearShape)
    {
        var stand = new ScriptStand(Script);
        Fill(stand.AddTable("T1", OriginalId, 10), yearShape, "a", 7m);
        Other(stand.AddTable("T2", OriginalOther, 11), 1m, 2m);
        Fill(stand.AddTable("T1", CopyId, 10, sheetCopyId: 5), yearShape, "a", 70m);
        Other(stand.AddTable("T2", CopyOther, 11, sheetCopyId: 5), 10m, 20m);
        if (yearShape)
        {
            stand.WithMonthAlias("T1", "Hours", 1, "Hours_M01");
        }

        foreach (var (column, source) in new[] { ("C", LiveSource), ("C2", UpperCaseSource), ("C3", DeletedSource) })
        {
            stand.WithBinding(new ColumnResultBinding(10, stand.ColumnId("T1", column), source, "S", "{}", [source]));
        }

        stand.SnapshotFilter = s => Rename(s, stand);
        return stand;
    }

    private static void Fill(StandTable table, bool yearShape, string key, decimal value)
    {
        table.Column("K", CellDataType.String).Column("State", CellDataType.String).Column("State2", CellDataType.String)
            .Column("Old").Column("Missing").Column("Hours")
            .Column("C", CellDataType.Calculated).Column("C2", CellDataType.Calculated).Column("C3", CellDataType.Calculated)
            .Column("Hours_M01", month: 1);
        var hours = yearShape ? "Hours_M01" : "Hours";

        // The later of two equal codes decides, whatever its case: R1 is active, R2 is not.
        table.Row("R1", ("K", key), ("State", "off"), ("State2", "on"), ("Old", 3m), ("Missing", 4m), (hours, value))
            .Row("R2", ("K", key), ("State", "on"), ("State2", "off"), (hours, value));
    }

    private static void Other(StandTable table, decimal first, decimal second)
        => table.Column("K", CellDataType.String).Column("V")
            .Row("G1", ("K", "a"), ("V", first)).Row("G2", ("K", "a"), ("V", second)).Row("G3", ("K", "b"), ("V", 500m));

    /// <summary>State2 becomes a second "STATE", C2 a second "c", C3 a deleted "C"; Old is deleted; Missing is not in the version.</summary>
    private static TemplateVersionSnapshot Rename(TemplateVersionSnapshot snapshot, ScriptStand stand)
    {
        var columns = new Dictionary<int, ColumnDef>();
        foreach (var (id, column) in snapshot.ColumnsById)
        {
            if (id == stand.ColumnId("T1", "Missing"))
            {
                continue;
            }

            columns[id] = id == stand.ColumnId("T1", "State2") ? Column(column, "STATE")
                : id == stand.ColumnId("T1", "C2") ? Column(column, "c")
                : id == stand.ColumnId("T1", "C3") ? Deleted(Column(column, "C"))
                : id == stand.ColumnId("T1", "Old") ? Deleted(Column(column, "Old"))
                : column;
        }

        return snapshot with { ColumnsById = columns };
    }

    private static ColumnDef Column(ColumnDef from, string code)
    {
        var column = new ColumnDef(
            from.TableDefId, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), from.Ordinal, from.DataType);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(column, from.Id);
        return column;
    }

    private static ColumnDef Deleted(ColumnDef column)
    {
        column.SoftDelete(1, new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        return column;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Repeated_deleted_and_missing_columns_and_a_sheet_copy_resolve_as_named(bool yearShape)
    {
        var stand = Stand(yearShape);
        var module = stand.Module;
        var period = new PeriodKey(ScriptStand.PeriodValue);

        foreach (var (instance, value, sum) in new[] { (OriginalId, 7m, 3m), (CopyId, 70m, 30m) })
        {
            var table = stand.Tables.Single(t => t.InstanceId == instance);
            var match = await stand.SelectAsync(table);
            Assert.Equal("R1", Assert.Single(match.Matches).RowKey);

            var input = Assert.Single(await stand.InputBuilder.BuildAsync(
                instance, ["R1"], period, stand.Methodology, CancellationToken.None));

            // A deleted column still gives its argument, a column outside the version does not; the order is the order of the cells.
            string[] codes = yearShape
                ? ["K", "State", "STATE", "Old", "Hours_M01", "Hours"]
                : ["K", "State", "STATE", "Old", "Hours"];
            Assert.Equal(codes, input.Arguments.Select(a => a.ArgumentCode));
            Assert.Equal(value, input.Arguments.Single(a => a.ArgumentCode == "Hours").Value);

            // Both live spellings are read, the deleted column is not, and each from the instance of this copy.
            var reads = await module.ReadsBindingsAsync(stand.Methodology, instance, new DateOnly(2099, 1, 31), CancellationToken.None);
            Assert.Equal(
                [(LiveSource, instance), (UpperCaseSource, instance)],
                reads.OrderBy(r => r.MethodologyId));

            var (output, _) = await stand.RunAsync("R1", table);
            Assert.Equal(sum, ScriptStand.Value(output, "S"));
        }
    }
}
