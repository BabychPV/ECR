using System.Text.Json.Serialization;

namespace Ecr.Application.Documents.Dto;

/// <summary>
/// doc-server-paging (PR 1): rows of one page of a table (<c>GET …/rows?from&amp;count&amp;rowset</c>,
/// <c>POST …/rows/by-keys</c>).
/// </summary>
/// <remarks>
/// <see cref="Page"/> is the compact slice of these rows only, with the same rights, masking and maps as the full
/// slice; its columns and header groups are empty, because the frame (<c>/compact?rows=0</c>) owns them.
/// <see cref="TotalRows"/> and <see cref="RowsetToken"/> describe the whole table NOW; <see cref="RowsetChanged"/> is
/// <c>true</c> when the request's <c>rowset</c> differs from it, so pages fetched with the old token are stale.
/// </remarks>
/// <param name="From">Grid position of the first row; for <c>by-keys</c> - only with ONE key (a jump to a row that is not loaded), otherwise <c>null</c>.</param>
/// <param name="TotalRows">Rows in the table.</param>
/// <param name="RowsetToken">Token of the current row order.</param>
/// <param name="RowsetChanged">The request's <c>rowset</c> was given and is not the current one.</param>
/// <param name="Page">The rows and their maps.</param>
public sealed record CompactRowsPageDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? From,
    int TotalRows,
    string RowsetToken,
    bool RowsetChanged,
    CompactTableSliceDto Page);

/// <summary>
/// doc-server-paging: the rows of the WHOLE table whose reference is lost (<c>GET …/rows/lost-references</c>), whatever pages the reader has loaded.
/// </summary>
/// <param name="Total">How many there are, listed here or not.</param>
/// <param name="Positions">Grid positions of the listed rows, in the order of the page.</param>
/// <param name="Page">The first of them in grid order, with the rights, masking and maps of any other page.</param>
public sealed record LostReferenceRowsDto(int Total, IReadOnlyList<int> Positions, CompactRowsPageDto Page);

/// <summary>doc-server-paging (PR 1): Options <c>Documents:Paging</c> and the page size derived for one table.</summary>
/// <param name="CellBudget">Cells per page.</param>
/// <param name="MinRows">Smallest page.</param>
/// <param name="MaxRows">Largest page, and the most rows one request may ask for.</param>
/// <param name="PageRows"><c>clamp(floor(CellBudget / visible columns), MinRows, MaxRows)</c>.</param>
public sealed record TablePagingDto(int CellBudget, int MinRows, int MaxRows, int PageRows);

/// <summary>doc-server-paging (PR 1): body of <c>POST …/rows/by-keys</c>.</summary>
/// <param name="RowKeys">Row keys (at most <c>Documents:Paging:MaxRows</c>).</param>
/// <param name="Rowset">Token the client holds; <c>null</c> - none.</param>
public sealed record RowsByKeysRequest(IReadOnlyList<string> RowKeys, string? Rowset = null);
