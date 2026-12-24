using System.Reflection;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Domain.Tests.Configuration;

/// <summary>fx-month-rows-two-numbers: the month of a row decides what an approval protects, so a table must prove its months or gets none.</summary>
[Trait("Requirement", "fx-month-rows-two-numbers")]
public sealed class RowMonthProofTests
{
    private static readonly string[] English =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    private static readonly string[] Russian =
        ["Январь", "Февраль", "Март", "Апрель", "Май", "Июнь", "Июль", "Август", "Сентябрь", "Октябрь", "Ноябрь", "Декабрь"];

    [Fact]
    public void Twelve_named_blocks_of_the_same_size_give_twelve_months()
    {
        var rows = Year(i => $"{English[i]} - {Russian[i]}", below: _ => 2);

        var (months, reason) = RowMonthProof.Prove(rows);

        Assert.Null(reason);
        Assert.Equal(Enumerable.Range(1, 12), rows.Where(r => r.ParentRowDefId is null).Select(r => (int)months![r.Id]));
    }

    [Fact]
    public void Nothing_is_guessed()
    {
        Assert.Contains("11 rows", Refusal(Year(i => English[i], count: 11)), StringComparison.Ordinal);
        Assert.Contains("same number of rows", Refusal(Year(i => English[i], below: i => i == 4 ? 3 : 2)), StringComparison.Ordinal);
        Assert.Contains("names no month", Refusal(Year(i => i == 6 ? "Block 7" : English[i])), StringComparison.Ordinal);
        Assert.Contains("several months", Refusal(Year(i => i == 6 ? "July or August" : English[i])), StringComparison.Ordinal);
        Assert.Contains("the same month", Refusal(Year(i => English[i == 6 ? 7 : i])), StringComparison.Ordinal);

        // The key says a month, the label does not: a key is never read.
        Assert.Contains("names no month", Refusal(Year(i => $"Block {i + 1}")), StringComparison.Ordinal);
    }

    /// <summary>The nearest month above counts; a row without one belongs to every month; a circle of parents ends.</summary>
    [Fact]
    public void A_row_takes_the_month_above_it()
    {
        var rows = new List<RowDef> { Row(1, "Feb", null), Row(2, "Line", 1), Row(3, "Detail", 2), Row(4, "Total", null), Row(5, "A", 6), Row(6, "B", 5) };
        rows[0].SetMonthNumber(2);

        var months = RowMonths.Resolve(rows);

        Assert.Equal(["Detail:2", "Feb:2", "Line:2"], months.Select(m => $"{m.Key.RowKey}:{m.Value}").Order(StringComparer.Ordinal));
        Assert.Throws<ArgumentOutOfRangeException>(() => rows[3].SetMonthNumber(13));
    }

    private static string Refusal(List<RowDef> rows)
    {
        var (months, reason) = RowMonthProof.Prove(rows);
        Assert.Null(months);
        return reason!;
    }

    private static List<RowDef> Year(Func<int, string> label, int count = 12, Func<int, int>? below = null)
    {
        var rows = new List<RowDef>();
        for (var i = 0; i < count; i++)
        {
            var id = (i * 100) + 1;
            rows.Add(Row(id, $"M{i + 1:00}", null, label(i)));
            rows.AddRange(Enumerable.Range(1, below?.Invoke(i) ?? 0).Select(n => Row(id + n, $"M{i + 1:00}_{n}", id, "Line")));
        }

        return rows;
    }

    private static RowDef Row(int id, string key, int? parent, string label = "Row")
    {
        var row = new RowDef(7, RowKey.Create(key), id, new LocalizedText(new Dictionary<string, string> { ["en"] = label }), RowKind.Item);
        typeof(Entity<int>).GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)!.SetValue(row, id);
        row.SetParent(parent);
        return row;
    }
}
