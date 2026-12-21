using System.Buffers.Binary;
using System.Globalization;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Security;

namespace Ecr.Application.Documents.Paging;

/// <summary>
/// doc-server-paging (§4, PR 5 server part): the totals row of a table without the client holding the whole slice
/// (<c>GET …/tables/{id}/totals</c>).
/// </summary>
/// <remarks>
/// The rows go through the SAME pipeline as the grid (<see cref="GetTableSliceHandler.HandleRowsAsync"/>: rights,
/// column Deny and owner masking, calculated overlays), in chunks of <see cref="GetTableSliceHandler.MaxHeadRows"/>
/// rows, so memory per request is bounded and a masked cell takes no part. The value of a cell is the one the grid
/// shows (<c>gridTotals.ts</c>): cell, else row default, else column default; summed columns are the same four
/// types; an empty or non-numeric value is not an addend; a column without addends is absent.
/// <see cref="TableTotalsDto.Watermark"/> is the highest row version read: an own edit whose PATCH returned a version
/// at or below it is already in the sums, a newer one is not (the client adds only those, R5).
/// If the row order changes between chunks the pass is repeated (at most 3 times).
/// </remarks>
/// <param name="slices">The slice pipeline.</param>
public sealed class GetTableTotalsHandler(GetTableSliceHandler slices)
{
    private static readonly HashSet<string> Summed = new(StringComparer.Ordinal) { "Decimal", "Int", "Formula", "Calculated" };

    /// <summary>Totals of the summed visible columns of the whole table.</summary>
    /// <returns>Sum and addend count per column code, the watermark, the row count and the rowsetToken.</returns>
    public async Task<TableTotalsDto> HandleAsync(
        long documentId, long tableInstanceId, AccessProfile profile, string language, CancellationToken ct)
    {
        TableTotalsDto? result = null;
        for (var attempt = 0; attempt < 3 && result is null; attempt++)
        {
            result = await PassAsync(documentId, tableInstanceId, profile, language, attempt == 2, ct).ConfigureAwait(false);
        }

        return result!;
    }

    private async Task<TableTotalsDto?> PassAsync(
        long documentId, long tableInstanceId, AccessProfile profile, string language, bool last, CancellationToken ct)
    {
        var sums = new Dictionary<string, (decimal Sum, int Count)>(StringComparer.Ordinal);
        ulong watermark = 0;
        string? token = null;
        var total = 0;
        for (var from = 0; token is null || from < total; from += GetTableSliceHandler.MaxHeadRows)
        {
            var (page, totalRows, rowsetToken) = await slices
                .HandleRowsAsync(documentId, tableInstanceId, profile, language, from, GetTableSliceHandler.MaxHeadRows, keys: null, ct)
                .ConfigureAwait(false);
            if (token is not null && !string.Equals(token, rowsetToken, StringComparison.Ordinal) && !last)
            {
                return null;
            }

            (token, total) = (rowsetToken, totalRows);
            var columns = page.Columns.Where(c => Summed.Contains(c.DataType)).ToList();
            foreach (var row in page.Rows)
            {
                watermark = Math.Max(watermark, VersionOrder(row.RowVersion));
                foreach (var column in columns)
                {
                    // Explicit emptiness (null) falls to the defaults too, as `row.cells[code] ?? default` in the grid.
                    var value = row.Cells.GetValueOrDefault(column.Code)
                        ?? row.Defaults?.GetValueOrDefault(column.Code) ?? column.DefaultValue;
                    if (AddendOf(value) is { } addend)
                    {
                        var (sum, count) = sums.GetValueOrDefault(column.Code);
                        sums[column.Code] = (sum + addend, count + 1);
                    }
                }
            }
        }

        var bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, watermark);
        return new TableTotalsDto(
            sums.ToDictionary(kv => kv.Key, kv => new ColumnTotalDto(CompactTableSliceDto.Normalize(kv.Value.Sum), kv.Value.Count), StringComparer.Ordinal),
            Convert.ToBase64String(bytes),
            total,
            token ?? string.Empty);
    }

    /// <summary>A row version (base64 of SQL <c>rowversion</c>, 8 bytes big-endian) as a number; unreadable - 0.</summary>
    /// <param name="rowVersion">Row version.</param>
    /// <returns>Its order.</returns>
    public static ulong VersionOrder(string? rowVersion)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        return !string.IsNullOrEmpty(rowVersion) && Convert.TryFromBase64String(rowVersion, buffer, out var written) && written == sizeof(ulong)
            ? BinaryPrimitives.ReadUInt64BigEndian(buffer)
            : 0;
    }

    private static decimal? AddendOf(object? value) => value switch
    {
        decimal d => d,
        int i => i,
        long l => l,
        double x => (decimal)x,
        string s when decimal.TryParse(s.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };
}
