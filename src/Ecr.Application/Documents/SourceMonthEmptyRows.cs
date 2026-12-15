// src/Ecr.Application/Documents/SourceMonthEmptyRows.cs
using Ecr.Domain.Enums;
using Ecr.Domain.Services;

namespace Ecr.Application.Documents;

/// <summary>Рядок документа-споживача за один місяць: те, з чого видно, чи зачеплено його порожнім складом газу.</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="Texts">Тексти комірок рядка: текстові значення й назви записів Lookup-комірок (паливо, потік).</param>
/// <param name="EnteredValues">Введені людиною числа ЦЬОГО місяця (без розрахункових комірок); порожньо — нічого не введено.</param>
/// <param name="HasResult">Чи має рядок за цей місяць хоч один результат методології.</param>
public sealed record SourceMonthConsumerRow(
    long TableInstanceId,
    string RowKey,
    IReadOnlyCollection<string?> Texts,
    IReadOnlyCollection<decimal> EnteredValues,
    bool HasResult);

/// <summary>Рядок, порахований на місяці потоку без складу газу.</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="Streams">Порожні потоки, які читає рядок (за алфавітом, без повторів).</param>
public sealed record SourceMonthEmptyRow(long TableInstanceId, string RowKey, IReadOnlyList<string> Streams);

/// <summary>
/// land-gas-silent-zero (R3): рядки документа-споживача, чий результат місяця пораховано на порожньому складі газу.
/// Лише читання: значень, результатів і прогонів не змінює.
/// </summary>
/// <remarks>
/// <para>
/// Потік рядка — текст палива чи потоку за парами «текст → префікс потоку», які викликач виводить із формул
/// (<c>Ecr.Expressions.Binding.SourceTableMappings</c>: довідник, що названо в аргументі таблиці <c>DOCVALUE</c>, і
/// гілки умови), а не з кодів шаблонів чи довідників у коді. Ключ — канонічний (<see cref="RegistryKeyNormalizer"/>), як у
/// знімку довідників.
/// </para>
/// <para>
/// Не проблема («нуль за задумом»): рідке паливо чи текст поза словником; рядок без результату (неактивний, бракує
/// входів — там своя проблема); рядок, де введені числа місяця є і всі вони 0 (газ не спалювали). Рядок, де не введено
/// НІЧОГО, зачеплений: частина методик рахує лише зі складу й констант (doc 96 LTD-A36).
/// </para>
/// </remarks>
public static class SourceMonthEmptyRows
{
    /// <summary>Знаходить зачеплені рядки одного місяця.</summary>
    /// <param name="rows">Рядки таблиць, що читають склад газу.</param>
    /// <param name="prefixByText">Словник потоків: текст → префікс.</param>
    /// <param name="emptyStreams">Префікси потоків, чий склад цього місяця порожній.</param>
    /// <returns>Зачеплені рядки в порядку входу.</returns>
    public static IReadOnlyList<SourceMonthEmptyRow> Match(
        IEnumerable<SourceMonthConsumerRow> rows,
        IEnumerable<KeyValuePair<string, string>> prefixByText,
        IEnumerable<string> emptyStreams)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(prefixByText);
        ArgumentNullException.ThrowIfNull(emptyStreams);

        var empty = emptyStreams.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (empty.Count == 0)
        {
            return [];
        }

        var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (text, prefix) in prefixByText)
        {
            if (KeyOf(text) is { } key)
            {
                prefixes.TryAdd(key, prefix);
            }
        }

        var result = new List<SourceMonthEmptyRow>();
        foreach (var row in rows)
        {
            if (!row.HasResult || (row.EnteredValues.Count > 0 && row.EnteredValues.All(v => v == 0m)))
            {
                continue;
            }

            var streams = row.Texts
                .Select(t => KeyOf(t) is { } key && prefixes.TryGetValue(key, out var prefix) ? prefix : null)
                .OfType<string>()
                .Where(empty.Contains)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (streams.Count > 0)
            {
                result.Add(new SourceMonthEmptyRow(row.TableInstanceId, row.RowKey, streams));
            }
        }

        return result;
    }

    private static string? KeyOf(string? text) => RegistryKeyNormalizer.NormalizePart(CellDataType.String, text);
}
