using Ecr.Application.Documents.Dto;

namespace Ecr.Application.Documents.TableQuery;

/// <summary>Search in the set filter list (<c>POST …/columns/{code}/distinct</c>): in the body, because it may be document data.</summary>
/// <param name="Search">Part of a value, or of the label of a lookup value, in any case; <c>null</c> or blank - no search.</param>
public sealed record ColumnDistinctRequest(string? Search);

/// <summary>
/// Result of one «Apply» on the server (<c>POST …/tables/{id}/query</c>, doc-server-paging §2): the view's row keys in
/// display order. The client keeps them fixed until «Refresh» and loads the rows by key.
/// </summary>
/// <param name="ViewToken">Opaque id of this result (cache key of the view's pages); the same order, the same token.</param>
/// <param name="Matched">Shown data rows.</param>
/// <param name="Total">All data rows.</param>
/// <param name="RowKeys">Row keys in display order (data rows that match, their groups and structural rows).</param>
/// <param name="Groups">«k of n» of every group row.</param>
/// <param name="Totals">
/// Sum and addend count per summed visible column over the MATCHING data rows; a column without addends is absent, a column
/// the reader does not see never appears.
/// </param>
/// <param name="Watermark">
/// As in <c>GET …/totals</c>, for the rows and the totals alike: every edit with a row version at or below it is in them, none
/// above it is; <c>null</c> - not settled.
/// </param>
public sealed record TableQueryResultDto(
    string ViewToken,
    int Matched,
    int Total,
    IReadOnlyList<string> RowKeys,
    IReadOnlyList<GroupCountDto> Groups,
    IReadOnlyDictionary<string, ColumnTotalDto> Totals,
    string? Watermark);

/// <summary>«k of n» of one group row.</summary>
/// <param name="RowKey">Group row.</param>
/// <param name="Shown">Data rows of its subtree that match.</param>
/// <param name="Total">Data rows of its subtree.</param>
public sealed record GroupCountDto(string RowKey, int Shown, int Total);

/// <summary>
/// Set filter list of one column (<c>GET …/columns/{code}/distinct</c>, owner decision 21.12): the first
/// <see cref="Cap"/> values by count; with <see cref="Truncated"/> the list shows «showing N of M, refine by search»
/// (<c>grid.query.distinctTruncated</c>).
/// </summary>
/// <param name="Values">Values, most frequent first.</param>
/// <param name="Truncated">There are more distinct values than <see cref="Cap"/>.</param>
/// <param name="TotalDistinct">Distinct values in all (M); with a search - all that match it.</param>
/// <param name="Cap">The cap (N), from <c>Documents:Paging:DistinctCap</c>.</param>
public sealed record ColumnDistinctDto(
    IReadOnlyList<DistinctValueDto> Values,
    bool Truncated,
    int TotalDistinct,
    int Cap);

/// <summary>One value of the set filter list.</summary>
/// <param name="Value">Value as the filter sends it back (<c>''</c> - blank; lookup - entry id).</param>
/// <param name="Label">Lookup entry label in the reader's language; <c>null</c> for other columns and for blank.</param>
/// <param name="Count">Data rows holding it.</param>
public sealed record DistinctValueDto(string Value, string? Label, int Count);
