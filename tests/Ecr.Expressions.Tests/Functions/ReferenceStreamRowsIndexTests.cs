// tests/Ecr.Expressions.Tests/Functions/ReferenceStreamRowsIndexTests.cs
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Expressions.Tests.Functions;

/// <summary>
/// ✎ PERF-2 (аудит calc-perf): індекс рядків довідкового потоку за значеннями ключа дає РІВНО той самий рядок, що й
/// колишній перегляд назад від межі <c>asOf</c> (еталон — <see cref="Reference"/>, перенесений сюди дослівно): той самий
/// порядок (час = <c>RowDate ?? SourceTime</c>, далі <c>SourceTime</c>, далі <c>RowKey</c>), рівні часи, <c>RowDate</c>
/// NULL, ключ числом і текстом, без регістру й з пробілами, відсутня колонка, NULL-ключ.
/// </summary>
/// <remarks>
/// Мутаційний доказ (локально): у <c>ReferenceStreamRows.Latest</c> брати першу позицію кортежу замість найпізнішої до межі —
/// червоніє <see cref="Індекс_дає_той_самий_рядок_що_перегляд_назад"/>.
/// </remarks>
public sealed class ReferenceStreamRowsIndexTests
{
    private static readonly DateTime Day0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Індекс_дає_той_самий_рядок_що_перегляд_назад()
    {
        var random = new Random(20261212);
        object?[] units = ["U1", "u1", " U1 ", "U2", 1m, 1.0m, "1", " 1.00 ", 2, 2L, 2.0d, null, "x"];
        var rows = new List<ReferenceStreamRow>();
        for (var i = 0; i < 400; i++)
        {
            var time = Day0.AddDays(random.Next(0, 40));
            DateTime? rowDate = random.Next(3) == 0 ? null : Day0.AddDays(random.Next(0, 40));
            var values = new List<KeyValuePair<string, object?>>
            {
                new(random.Next(2) == 0 ? "Unit" : "UNIT", units[random.Next(units.Length)]),
                new("Value", i),
            };
            if (random.Next(4) != 0)
            {
                values.Add(new("Site", random.Next(3) == 0 ? "A" : "b"));
            }

            rows.Add(new ReferenceStreamRow("r" + random.Next(0, 1000).ToString("D4", System.Globalization.CultureInfo.InvariantCulture), time, rowDate, values));
        }

        var indexed = new ReferenceStreamRows(rows);
        var reference = Sorted(rows);
        object?[] keyValues = ["U1", "u1", "U2", 1, "1.0", 2m, "2", null, "x", "missing", "a", "B"];
        for (var q = 0; q < 2000; q++)
        {
            var asOf = Day0.AddDays(random.Next(-1, 42)).AddHours(random.Next(0, 2) * 12);
            List<ReferenceStreamKey> keys = random.Next(3) switch
            {
                0 => [new("unit", keyValues[random.Next(keyValues.Length)])],
                1 => [new("Unit", keyValues[random.Next(keyValues.Length)]), new("site", keyValues[random.Next(keyValues.Length)])],
                _ => [new("Nope", keyValues[random.Next(keyValues.Length)])],
            };

            var expected = Reference(reference, asOf, keys);
            var actual = indexed.Latest(asOf, keys);
            Assert.Same(expected, actual);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Рівний_час_вирішують_SourceTime_і_RowKey_а_RowDate_NULL_бере_SourceTime()
    {
        var a = new ReferenceStreamRow("b", Day0.AddHours(1), Day0, [new("Unit", "U1"), new("V", 1)]);
        var b = new ReferenceStreamRow("a", Day0.AddHours(2), Day0, [new("Unit", "U1"), new("V", 2)]);
        var c = new ReferenceStreamRow("c", Day0.AddHours(2), Day0, [new("Unit", "u1 "), new("V", 3)]);
        var d = new ReferenceStreamRow("d", Day0.AddHours(5), null, [new("Unit", "U1"), new("V", 4)]);
        var rows = new ReferenceStreamRows([d, c, b, a]);

        Assert.Same(c, rows.Latest(Day0, [new("Unit", "U1")]));
        Assert.Same(c, rows.Latest(Day0.AddHours(4), [new("UNIT", "U1")]));
        Assert.Same(d, rows.Latest(Day0.AddHours(5), [new("Unit", "U1")]));
        Assert.Null(rows.Latest(Day0.AddTicks(-1), [new("Unit", "U1")]));
    }

    /// <summary>Колишній <c>Latest</c> дослівно: сортування й перегляд назад від межі.</summary>
    private static ReferenceStreamRow? Reference(ReferenceStreamRow[] sorted, DateTime asOf, IReadOnlyList<ReferenceStreamKey> keys)
    {
        var bound = 0;
        while (bound < sorted.Length && sorted[bound].Time <= asOf)
        {
            bound++;
        }

        for (var i = bound - 1; i >= 0; i--)
        {
            var row = sorted[i];
            var all = true;
            foreach (var key in keys)
            {
                row.Values.TryGetValue(key.Column, out var value);
                if (!ReferenceStreamForms.KeyEquals(value, key.Value))
                {
                    all = false;
                    break;
                }
            }

            if (all)
            {
                return row;
            }
        }

        return null;
    }

    private static ReferenceStreamRow[] Sorted(IEnumerable<ReferenceStreamRow> rows)
        => [.. rows.OrderBy(r => r.Time).ThenBy(r => r.SourceTime).ThenBy(r => r.RowKey, StringComparer.Ordinal)];
}
