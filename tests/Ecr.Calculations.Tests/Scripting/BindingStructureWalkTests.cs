using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// Preparing a methodology binding must not walk the whole template structure: the number of full walks over all columns and all sheets
/// is the same for 10 and for 1,000 bindings.
/// </summary>
/// <remarks>
/// The walks are counted on the snapshot itself, so the test does not depend on how the product avoids them. It uses the real selector,
/// input builder and script module.
/// </remarks>
public sealed class BindingStructureWalkTests
{
    private const string Script =
        "rows from T1 where row.State == 'on';\ntable G = T2;\noutput S: kg = row.A + row.C + Sum(G.V where G.K == row.K);";

    /// <summary>Two template shapes: one value column per period, and a year with month columns and month aliases.</summary>
    /// <param name="yearShape">Year layout.</param>
    private static ScriptStand Stand(bool yearShape)
    {
        var stand = new ScriptStand(Script);
        var main = stand.AddTable("T1").Column("K", CellDataType.String).Column("State", CellDataType.String).Column("C", CellDataType.Calculated);
        var other = stand.AddTable("T2").Column("K", CellDataType.String).Column("V");
        if (yearShape)
        {
            main.Column("A_M01", month: 1).Column("A_M02", month: 2)
                .Row("R1", ("K", "a"), ("State", "on"), ("A_M01", 7m), ("A_M02", 100m))
                .Row("R2", ("K", "a"), ("State", "off"), ("A_M01", 9m));
            stand.WithMonthAlias("T1", "A", 1, "A_M01");
        }
        else
        {
            main.Column("A")
                .Row("R1", ("K", "a"), ("State", "on"), ("A", 7m))
                .Row("R2", ("K", "a"), ("State", "off"), ("A", 9m));
        }

        other.Row("G1", ("K", "a"), ("V", 1m)).Row("G2", ("K", "a"), ("V", 2m)).Row("G3", ("K", "b"), ("V", 50m));
        return stand;
    }

    private static async Task<(int Columns, int Sheets)> WalksAsync(bool yearShape, int bindings)
    {
        var stand = Stand(yearShape);
        CountingColumns? columns = null;
        CountingSheets? sheets = null;
        stand.SnapshotFilter = s => s with
        {
            ColumnsById = columns = new CountingColumns(s.ColumnsById),
            Sheets = sheets = new CountingSheets(s.Sheets),
        };
        var module = stand.Module;
        var period = new PeriodKey(ScriptStand.PeriodValue);
        for (var i = 0; i < bindings; i++)
        {
            await module.ReadsBindingsAsync(stand.Methodology, stand.Main.InstanceId, new DateOnly(2099, 1, 31), CancellationToken.None);
            var context = await module.PrepareAsync(stand.Methodology, ScriptStand.DocumentId, period, CancellationToken.None);
            var runtime = (ScriptRuntime)context.ScriptRuntime!;
            var match = await stand.Selector.MatchAsync(
                context.Script!, stand.Main.InstanceId, runtime.EntryIdText, CancellationToken.None);
            var row = Assert.Single(match.Matches);
            Assert.Equal("R1", row.RowKey);

            var input = Assert.Single(await stand.InputBuilder.BuildAsync(
                stand.Main.InstanceId, [row.RowKey], period, stand.Methodology, CancellationToken.None));
            Assert.Equal(7m, input.Arguments.Single(a => a.ArgumentCode == "A").Value);
            await module.ExecuteAsync(context, input, CancellationToken.None);
        }

        return (columns!.Walks, sheets!.Walks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Full_structure_walks_do_not_grow_with_the_number_of_bindings(bool yearShape)
    {
        var few = await WalksAsync(yearShape, bindings: 10);
        var many = await WalksAsync(yearShape, bindings: 1_000);

        Assert.Equal(few, many);
        Assert.True(few is { Columns: <= 1, Sheets: <= 1 }, $"One index per template version is enough, but there were {few} walks.");
    }

    private sealed class CountingColumns(IReadOnlyDictionary<int, ColumnDef> inner) : IReadOnlyDictionary<int, ColumnDef>
    {
        public int Walks { get; private set; }

        public int Count => inner.Count;

        public IEnumerable<int> Keys => Walk(inner.Keys);

        public IEnumerable<ColumnDef> Values => Walk(inner.Values);

        public ColumnDef this[int key] => inner[key];

        public bool ContainsKey(int key) => inner.ContainsKey(key);

        public bool TryGetValue(int key, [MaybeNullWhen(false)] out ColumnDef value) => inner.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<int, ColumnDef>> GetEnumerator() => Walk(inner).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private IEnumerable<T> Walk<T>(IEnumerable<T> items)
        {
            Walks++;
            return items;
        }
    }

    private sealed class CountingSheets(IReadOnlyList<SheetDef> inner) : IReadOnlyList<SheetDef>
    {
        public int Walks { get; private set; }

        public int Count => inner.Count;

        public SheetDef this[int index] => inner[index];

        public IEnumerator<SheetDef> GetEnumerator()
        {
            Walks++;
            return inner.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
