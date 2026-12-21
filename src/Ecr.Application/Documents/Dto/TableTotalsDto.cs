namespace Ecr.Application.Documents.Dto;

/// <summary>doc-server-paging (§4): totals row of a table (<c>GET …/tables/{id}/totals</c>).</summary>
/// <param name="Columns">Summed visible columns with at least one addend: column code to total.</param>
/// <param name="Watermark">Highest row version read (base64, like <c>RowDto.RowVersion</c>): own edits at or below it are included.</param>
/// <param name="TotalRows">Rows in the table.</param>
/// <param name="RowsetToken">Token of the row order the totals were read in.</param>
public sealed record TableTotalsDto(
    IReadOnlyDictionary<string, ColumnTotalDto> Columns, string Watermark, int TotalRows, string RowsetToken);

/// <summary>Total of one column.</summary>
/// <param name="Sum">Sum of the addends.</param>
/// <param name="Count">How many cells took part.</param>
public sealed record ColumnTotalDto(decimal Sum, int Count);
