// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/RowUnpacker.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>Рядок після розпакування: колонки й значення в порядку, ключ рядка.</summary>
/// <param name="Values">Колонки й значення.</param>
/// <param name="RowKey">Ключ рядка потоку.</param>
public sealed record UnpackedRow(IReadOnlyList<KeyValuePair<string, object?>> Values, string RowKey);

/// <summary>Підсумок розпакування.</summary>
/// <param name="Rows">Рядки.</param>
/// <param name="DroppedSlots">Значень без роздільника, відкинутих правилом.</param>
/// <param name="DuplicateKeys">Рядків із ключем, що повторився (лишився останній).</param>
public sealed record UnpackResult(IReadOnlyList<UnpackedRow> Rows, int DroppedSlots, int DuplicateKeys);

/// <summary>
/// ✎ integ-calc-pi-1 (AC-4, DESIGN §2–3): загальне правило розпакування потоку. <see cref="CalcSubjectUnpackKind.None"/> —
/// рядок як є. <see cref="CalcSubjectUnpackKind.SplitSlots"/> — кожна колонка за шаблоном (<c>X*</c> або перелік через
/// <c>;</c>) містить «упакований» рядок слотів через роздільник → окремий рядок: колонки поза шаблоном + слоти за іменами й
/// типами потоку + службова <see cref="SourceColumnName"/> (звідки). Значення без роздільника відкидається, якщо так
/// налаштовано (еталон legacy: недоматеріалізований EF дає «0»). Ключ — колонки ключа + ключові слоти (або ім'я колонки).
/// </summary>
/// <remarks>⛔ Жодного імені потоку чи колонки в коді: усе — з конфігурації (людина 10.12).</remarks>
public static class RowUnpacker
{
    /// <summary>Службова колонка розпакованого рядка — колонка-джерело слотів.</summary>
    public const string SourceColumnName = "_SourceColumn";

    /// <summary>Розпаковує результат запиту за правилом потоку.</summary>
    /// <param name="stream">Налаштування потоку.</param>
    /// <param name="keyColumns">Колонки ключа рядка.</param>
    /// <param name="slots">Слоти.</param>
    /// <param name="table">Результат запиту.</param>
    public static UnpackResult Unpack(
        CalcSubjectStreamSettings stream, IReadOnlyList<string> keyColumns, IReadOnlyList<CalcSubjectSlotInfo> slots, ExternalTable table)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(table);

        var byKey = new Dictionary<string, UnpackedRow>(StringComparer.Ordinal);
        var order = new List<string>();
        var dropped = 0;
        var duplicates = 0;

        void Add(UnpackedRow row)
        {
            if (byKey.ContainsKey(row.RowKey))
            {
                duplicates++;
            }
            else
            {
                order.Add(row.RowKey);
            }

            byKey[row.RowKey] = row;
        }

        if (stream.UnpackKind != CalcSubjectUnpackKind.SplitSlots)
        {
            foreach (var raw in table.Rows)
            {
                var values = Zip(table.Columns, raw);
                Add(new UnpackedRow(values, Key(values, keyColumns, [])));
            }

            return new UnpackResult([.. order.Select(k => byKey[k])], 0, duplicates);
        }

        var matches = Pattern(stream.UnpackColumnPattern!);
        var packed = Enumerable.Range(0, table.Columns.Count).Where(i => matches(table.Columns[i])).ToArray();
        var baseColumns = Enumerable.Range(0, table.Columns.Count).Where(i => !packed.Contains(i)).ToArray();
        var keySlots = (stream.UnpackKeySlots ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var orderedSlots = slots.OrderBy(s => s.Ordinal).ToList();

        foreach (var raw in table.Rows)
        {
            var baseValues = baseColumns.Select(i => new KeyValuePair<string, object?>(table.Columns[i], raw[i])).ToList();
            foreach (var i in packed)
            {
                var text = RuleMatcher.Text(raw[i]);
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (!text.Contains(stream.UnpackSeparator!, StringComparison.Ordinal))
                {
                    if (stream.UnpackDropWithoutSeparator)
                    {
                        dropped++;
                        continue;
                    }
                }

                var parts = text.Split(stream.UnpackSeparator!);
                var values = new List<KeyValuePair<string, object?>>(baseValues);
                for (var s = 0; s < orderedSlots.Count; s++)
                {
                    var part = s < parts.Length ? parts[s].Trim() : null;
                    values.Add(new KeyValuePair<string, object?>(orderedSlots[s].Name, Typed(part, orderedSlots[s].DataType)));
                }

                values.Add(new KeyValuePair<string, object?>(SourceColumnName, table.Columns[i]));
                var suffix = keySlots.Length > 0 ? keySlots : [SourceColumnName];
                Add(new UnpackedRow(values, Key(values, keyColumns, suffix)));
            }
        }

        return new UnpackResult([.. order.Select(k => byKey[k])], dropped, duplicates);
    }

    /// <summary>Значення слота за типом: число й дата — інваріантно; не розбирається — текст як є.</summary>
    /// <param name="text">Текст слота.</param>
    /// <param name="dataType">Тип.</param>
    public static object? Typed(string? text, string dataType)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return dataType switch
        {
            CalcSubjectValueTypes.Number when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
            CalcSubjectValueTypes.Date when DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) => date,
            _ => text,
        };
    }

    /// <summary>Чи колонка відповідає шаблону: <c>X*</c> (маска) або перелік через <c>;</c>, без регістру.</summary>
    /// <param name="pattern">Шаблон.</param>
    public static Func<string, bool> Pattern(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        var items = pattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var regexes = items
            .Select(p => new Regex("^" + Regex.Escape(p).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            .ToList();
        return name => regexes.Any(r => r.IsMatch(name));
    }

    private static List<KeyValuePair<string, object?>> Zip(IReadOnlyList<string> columns, IReadOnlyList<object?> raw)
        => [.. columns.Select((c, i) => new KeyValuePair<string, object?>(c, i < raw.Count ? raw[i] : null))];

    private static string Key(IReadOnlyList<KeyValuePair<string, object?>> values, IReadOnlyList<string> keyColumns, IReadOnlyList<string> suffix)
    {
        var lookup = Lookup(values);
        return string.Join(';', keyColumns.Concat(suffix).Select(c => KeyText(lookup.TryGetValue(c, out var v) ? v : null)));
    }

    private static string KeyText(object? value) => value switch
    {
        DateTime t => t.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        _ => RuleMatcher.Text(value) ?? string.Empty,
    };

    /// <summary>Значення рядка за іменем колонки без регістру (перше входження).</summary>
    /// <param name="values">Колонки й значення.</param>
    public static Dictionary<string, object?> Lookup(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var lookup = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values)
        {
            lookup.TryAdd(name, value);
        }

        return lookup;
    }
}
