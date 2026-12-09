// src/Ecr.Application/Documents/Dto/CompactTableSliceDto.cs
using System.Text.Json.Serialization;

namespace Ecr.Application.Documents.Dto;

/// <summary>
/// ✎ perf-doc93: компактний зріз таблиці (<c>GET …/tables/{id}/compact</c>) — ТІ САМІ дані, що <see cref="TableSliceDto"/>,
/// але рядки без повторюваних ключів і без хвостових нулів десяткових.
/// </summary>
/// <remarks>
/// ⚠ Причина: HSE401 на live (doc 93: 6 430 рядків × 60 колонок, 292 тис. комірок) давав 9,5 МБ JSON, з них 9,3 МБ —
/// рядки: код колонки повторювався в кожній комірці, а <c>decimal(34,16)</c> їхав як <c>"6.0000000000000000"</c>.
/// Сериалізація, стиснення й розбір такого тіла були більшою частиною ~2 с запиту. Тут: коди колонок — один раз
/// (<see cref="CellColumns"/>), комірка рядка — пара «індекс колонки, значення» (<see cref="CompactRowDto.Cells"/>),
/// десяткове — без хвостових нулів (те саме число: <c>6.0000</c> = <c>6</c>).
/// Розгортає клієнт (<c>features/grid/sliceFetch.ts</c>) у <see cref="TableSliceDto"/> — решта клієнта формату не бачить.
/// Стара форма (<c>GET …/tables/{id}</c>) лишається для інших споживачів.
/// </remarks>
/// <param name="Slice">Зріз БЕЗ рядків (<see cref="TableSliceDto.Rows"/> порожній): колонки, мапи заборон, стилі тощо.</param>
/// <param name="CellColumns">Коди колонок, на які посилаються індекси в <see cref="CompactRowDto.Cells"/>.</param>
/// <param name="Rows">Рядки в тому самому порядку, що й у <see cref="TableSliceDto.Rows"/>.</param>
/// <param name="TotalRows">
/// ✎ perf-doc93: лише відповідь «першого екрана» (<c>?rows=</c>) — скільки рядків у зрізі всього (<see cref="Rows"/> — перші з
/// них). Немає — це весь зріз.
/// </param>
public sealed record CompactTableSliceDto(
    TableSliceDto Slice,
    IReadOnlyList<string> CellColumns,
    IReadOnlyList<CompactRowDto> Rows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalRows = null)
{
    /// <summary>Згортає повний зріз у компактний (ті самі дані, рядки — у тому самому порядку).</summary>
    /// <param name="slice">Повний зріз.</param>
    public static CompactTableSliceDto From(TableSliceDto slice)
    {
        ArgumentNullException.ThrowIfNull(slice);

        var columns = new List<string>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var rows = new List<CompactRowDto>(slice.Rows.Count);
        foreach (var row in slice.Rows)
        {
            var cells = new object?[row.Cells.Count * 2];
            var i = 0;
            foreach (var (code, value) in row.Cells)
            {
                if (!index.TryGetValue(code, out var at))
                {
                    at = columns.Count;
                    index[code] = at;
                    columns.Add(code);
                }

                cells[i++] = at;
                cells[i++] = value is decimal number ? Normalize(number) : value;
            }

            rows.Add(new CompactRowDto(
                row.RowKey,
                row.RowVersion,
                cells,
                row.Ordinal == 0 ? null : row.Ordinal,
                row.RowKind,
                row.Label,
                row.IsOrphaned ? true : null,
                row.Style,
                row.Defaults));
        }

        return new CompactTableSliceDto(slice with { Rows = [] }, columns, rows);
    }

    /// <summary>Те саме число без хвостових нулів дробової частини (<c>6.0000</c> → <c>6</c>, <c>0.0500</c> → <c>0.05</c>).</summary>
    /// <param name="value">Значення.</param>
    public static decimal Normalize(decimal value)
        => value / 1.000000000000000000000000000000000m;
}

/// <summary>✎ perf-doc93: рядок компактного зрізу. Поле, якого немає, — типове значення <see cref="RowDto"/>.</summary>
/// <param name="RowKey">Ідентичність рядка (<see cref="RowDto.RowKey"/>).</param>
/// <param name="RowVersion">Версія рядка (<see cref="RowDto.RowVersion"/>).</param>
/// <param name="Cells">
/// Пари «індекс у <see cref="CompactTableSliceDto.CellColumns"/>, значення» поспіль: <c>[0, "1.5", 3, null]</c>.
/// Присутня пара зі значенням <c>null</c> — явна порожнеча, відсутня — «не заповнювали» (R-B4), як і в <see cref="RowDto.Cells"/>.
/// </param>
/// <param name="Ordinal"><see cref="RowDto.Ordinal"/>; немає — 0.</param>
/// <param name="RowKind"><see cref="RowDto.RowKind"/>.</param>
/// <param name="Label"><see cref="RowDto.Label"/>; немає — <c>null</c>.</param>
/// <param name="IsOrphaned"><see cref="RowDto.IsOrphaned"/>; немає — <c>false</c>.</param>
/// <param name="Style"><see cref="RowDto.Style"/>; немає — <c>null</c>.</param>
/// <param name="Defaults"><see cref="RowDto.Defaults"/>; немає — <c>null</c>.</param>
public sealed record CompactRowDto(
    [property: JsonPropertyName("k")] string RowKey,
    [property: JsonPropertyName("v")] string RowVersion,
    [property: JsonPropertyName("c")] IReadOnlyList<object?> Cells,
    [property: JsonPropertyName("o"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Ordinal,
    [property: JsonPropertyName("t")] string RowKind,
    [property: JsonPropertyName("l"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label,
    [property: JsonPropertyName("x"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsOrphaned,
    [property: JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CellStyleDto? Style,
    [property: JsonPropertyName("d"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Defaults);
