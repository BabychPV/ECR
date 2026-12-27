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
/// <param name="Permissions">✎ D3: частина <see cref="TableSliceDto.CellPermissions"/> групами; решта (ключ поза рядками/колонками) — у мапі зрізу.</param>
/// <param name="Formats">✎ D3: частина <see cref="TableSliceDto.CellFormats"/> групами; решта — у мапі зрізу.</param>
/// <param name="NextCursor">
/// ✎ perf-open (all1217): лише сторінкова відповідь (<c>rows</c> чи <c>cursor</c> + <c>limit</c>) — непрозорий курсор наступної
/// сторінки; немає — сторінка остання.
/// </param>
public sealed record CompactTableSliceDto(
    TableSliceDto Slice,
    IReadOnlyList<string> CellColumns,
    IReadOnlyList<CompactRowDto> Rows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalRows = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompactPermissionMapDto? Permissions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompactFormatMapDto? Formats = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null)
{
    /// <summary>doc-server-paging (PR 1): page response only (<c>?rows=</c>, <c>rows=0</c> = frame) - token of the row order.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RowsetToken { get; init; }

    /// <summary>doc-server-paging (PR 1): page response only - the paging settings and the page size for this table.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TablePagingDto? Paging { get; init; }

    /// <summary>
    /// doc-server-paging: page response only - whether ANY live row of the table has a label, also one that is not loaded: the
    /// client lays the label column out from the first screen and the other columns never shift.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasRowLabels { get; init; }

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
                row.Defaults,
                row.ParentRowKey,
                row.UnitId,
                row.AddedAfterApproval ? true : null));
        }

        // ✎ D3 (all1217): покомірочні мапи — групами «колонка × значення → рядки» за індексами вже наявних списків, а
        // не ключем «рядок:колонка» на кожну комірку (T8_00: 6 898 відмов 421 КБ + 1 824 однакових формати 227 КБ).
        // Лише форма передачі: клієнт (`expandCompactSlice`) відновлює ТІ САМІ мапи; ключ, якого не розкласти на
        // рядок і колонку зрізу, лишається в мапі зрізу як був. Рішення про право не змінюються ні тут, ні в клієнті.
        var rowIndex = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        for (var r = 0; r < rows.Count; r++)
        {
            rowIndex.TryAdd(rows[r].RowKey, r);
        }

        var (permissions, permissionRest) = Group(slice.CellPermissions, rowIndex, columns, index, StringComparer.Ordinal);
        var (formats, formatRest) = slice.CellFormats is { Count: > 0 } cellFormats
            ? Group(cellFormats, rowIndex, columns, index, EqualityComparer<Ecr.Application.Templates.CellFormatDto>.Default)
            : (null, slice.CellFormats);

        return new CompactTableSliceDto(
            slice with { Rows = [], CellPermissions = permissionRest ?? slice.CellPermissions, CellFormats = formatRest },
            columns,
            rows,
            Permissions: permissions is { } p ? new CompactPermissionMapDto(p.Values, p.Groups) : null,
            Formats: formats is { } f ? new CompactFormatMapDto(f.Values, f.Groups) : null);
    }

    private static ((IReadOnlyList<T> Values, IReadOnlyList<CompactCellGroupDto> Groups)? Map, IReadOnlyDictionary<string, T>? Remaining) Group<T>(
        IReadOnlyDictionary<string, T> cells,
        Dictionary<string, int> rowIndex,
        List<string> columns,
        Dictionary<string, int> columnIndex,
        IEqualityComparer<T> comparer)
        where T : notnull
    {
        if (cells.Count == 0)
        {
            return (null, cells);
        }

        var values = new List<T>();
        var valueIndex = new Dictionary<T, int>(comparer);
        var groups = new Dictionary<(int Column, int Value), List<int>>();
        var rest = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var (key, value) in cells)
        {
            var colon = key.LastIndexOf(':');
            if (colon <= 0 || !rowIndex.TryGetValue(key[..colon], out var row))
            {
                rest[key] = value;
                continue;
            }

            var code = key[(colon + 1)..];
            if (!columnIndex.TryGetValue(code, out var column))
            {
                column = columns.Count;
                columnIndex[code] = column;
                columns.Add(code);
            }

            if (!valueIndex.TryGetValue(value, out var at))
            {
                at = values.Count;
                valueIndex[value] = at;
                values.Add(value);
            }

            if (!groups.TryGetValue((column, at), out var list))
            {
                groups[(column, at)] = list = [];
            }

            list.Add(row);
        }

        if (values.Count == 0)
        {
            return (null, cells);
        }

        var packed = groups
            .OrderBy(g => g.Key.Column).ThenBy(g => g.Key.Value)
            .Select(g =>
            {
                g.Value.Sort();
                return new CompactCellGroupDto(g.Key.Column, g.Key.Value, g.Value);
            })
            .ToList();
        return ((values, packed), rest);
    }

    /// <summary>Те саме число без хвостових нулів дробової частини (<c>6.0000</c> → <c>6</c>, <c>0.0500</c> → <c>0.05</c>).</summary>
    /// <param name="value">Значення.</param>
    public static decimal Normalize(decimal value)
        => value / 1.000000000000000000000000000000000m;
}

/// <summary>
/// ✎ D3 (all1217): права комірок зрізу групами. Комірка — рядок <c>Rows[r]</c> × колонка <c>CellColumns[c]</c>,
/// значення — <c>Values[v]</c>. Клієнт розгортає назад у мапу «рядок:колонка».
/// </summary>
/// <param name="Values">Різні значення мапи (причина відмови / формат), кожне один раз.</param>
/// <param name="Groups">Групи «колонка × значення → індекси рядків за зростанням».</param>
public sealed record CompactPermissionMapDto(
    [property: JsonPropertyName("values")] IReadOnlyList<string> Values,
    [property: JsonPropertyName("groups")] IReadOnlyList<CompactCellGroupDto> Groups);

/// <summary>✎ D3 (all1217): умовне форматування зрізу групами — як <see cref="CompactPermissionMapDto"/>.</summary>
/// <param name="Values">Різні формати, кожен один раз.</param>
/// <param name="Groups">Групи «колонка × формат → індекси рядків».</param>
public sealed record CompactFormatMapDto(
    [property: JsonPropertyName("values")] IReadOnlyList<Ecr.Application.Templates.CellFormatDto> Values,
    [property: JsonPropertyName("groups")] IReadOnlyList<CompactCellGroupDto> Groups);

/// <summary>Група комірок однієї колонки з однаковим значенням.</summary>
/// <param name="Column">Індекс у <see cref="CompactTableSliceDto.CellColumns"/>.</param>
/// <param name="Value">Індекс у <c>Values</c>.</param>
/// <param name="Rows">Індекси рядків у <see cref="CompactTableSliceDto.Rows"/>.</param>
public sealed record CompactCellGroupDto(
    [property: JsonPropertyName("c")] int Column,
    [property: JsonPropertyName("v")] int Value,
    [property: JsonPropertyName("r")] IReadOnlyList<int> Rows);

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
/// <param name="ParentRowKey"><see cref="RowDto.ParentRowKey"/>; absent - <c>null</c>.</param>
/// <param name="UnitId"><see cref="RowDto.UnitId"/>; absent - <c>null</c>.</param>
/// <param name="AddedAfterApproval"><see cref="RowDto.AddedAfterApproval"/>; absent - <c>false</c>.</param>
public sealed record CompactRowDto(
    [property: JsonPropertyName("k")] string RowKey,
    [property: JsonPropertyName("v")] string RowVersion,
    [property: JsonPropertyName("c")] IReadOnlyList<object?> Cells,
    [property: JsonPropertyName("o"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Ordinal,
    [property: JsonPropertyName("t")] string RowKind,
    [property: JsonPropertyName("l"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label,
    [property: JsonPropertyName("x"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsOrphaned,
    [property: JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CellStyleDto? Style,
    [property: JsonPropertyName("d"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Defaults,
    [property: JsonPropertyName("p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParentRowKey = null,
    [property: JsonPropertyName("u"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? UnitId = null,
    [property: JsonPropertyName("a"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AddedAfterApproval = null);
