using System.Text.Json.Serialization;

namespace Ecr.Application.Documents.Dto;

/// <summary>doc-server-paging (§4): totals row of a table (<c>GET …/tables/{id}/totals</c>).</summary>
/// <param name="Columns">Summed visible columns with at least one addend: column code to total.</param>
/// <param name="Watermark">
/// Every edit with a row version (base64, like <c>RowDto.RowVersion</c>) at or below it is in the sums, none above it is.
/// <c>null</c> - NOT settled: the table kept changing, or another transaction was open, while the totals were read. Such sums
/// are approximate: do not add own deltas to them, do not replace settled totals by them, ask again.
/// </param>
/// <param name="TotalRows">Rows in the table.</param>
/// <param name="RowsetToken">Token of the row order the totals were read in.</param>
public sealed record TableTotalsDto(
    IReadOnlyDictionary<string, ColumnTotalDto> Columns, string? Watermark, int TotalRows, string RowsetToken);

/// <summary>Total of one column.</summary>
/// <param name="Sum">Sum of the addends.</param>
/// <param name="Count">How many cells took part.</param>
/// <param name="Units">
/// E06: the same by the units of the rows, in the order the units first appear; nothing is converted. Absent - no row of the column has a
/// unit of its own. With several units <c>Sum</c> goes over all of them and is not shown as a total.
/// </param>
public sealed record ColumnTotalDto(
    decimal Sum, int Count,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<UnitTotalDto>? Units = null);

/// <summary>Total of the rows of one unit.</summary>
/// <param name="UnitId">Unit; <c>null</c> - the rows whose unit is not known.</param>
/// <param name="Sum">Sum of the addends.</param>
/// <param name="Count">How many cells took part.</param>
public sealed record UnitTotalDto(int? UnitId, decimal Sum, int Count);
