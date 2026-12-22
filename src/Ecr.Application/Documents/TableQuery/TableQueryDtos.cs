namespace Ecr.Application.Documents.TableQuery;

/// <summary>
/// Result of one «Apply» on the server (<c>POST …/tables/{id}/query</c>, doc-server-paging §2): the view's row keys in
/// display order. The client keeps them fixed until «Refresh» and loads the rows by key.
/// </summary>
/// <param name="ViewToken">Opaque id of this result (cache key of the view's pages); the same order, the same token.</param>
/// <param name="Matched">Shown data rows.</param>
/// <param name="Total">All data rows.</param>
/// <param name="RowKeys">Row keys in display order (data rows that match, their groups and structural rows).</param>
/// <param name="Groups">«k of n» of every group row.</param>
public sealed record TableQueryResultDto(
    string ViewToken,
    int Matched,
    int Total,
    IReadOnlyList<string> RowKeys,
    IReadOnlyList<GroupCountDto> Groups);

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
/// <param name="TotalDistinct">Distinct values in all (M).</param>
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
